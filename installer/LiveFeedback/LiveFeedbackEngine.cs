using System;
using System.Collections.Generic;

namespace BrBrDbTelemetry.LiveFeedback
{
    public sealed class TurnBenchmark
    {
        public int TurnIndex { get; init; }
        public string TurnName { get; init; }
        public int LapNum { get; init; }
        public double CornerTimeS { get; init; }
        public double StraightTimeS { get; init; }
        public double TotalTimeS { get; init; }
        public double ExitSpeedMs { get; init; }
        public double[] StraightDistsM { get; init; } = Array.Empty<double>();
        public double[] StraightSpeedsMs { get; init; } = Array.Empty<double>();
        public double[] CornerDistsM { get; init; } = Array.Empty<double>();
        public double[] CornerSpeedsMs { get; init; } = Array.Empty<double>();
        public double[] CornerTimesS { get; init; } = Array.Empty<double>();
        public double[] StraightTimesS { get; init; } = Array.Empty<double>();
    }

    public sealed class TurnExitEvent
    {
        public int TurnIndex { get; init; }
        public string TurnName { get; init; }
        public int LapNum { get; init; }
        public double CornerTimeS { get; init; }
        public double ExitSpeedMs { get; init; }
        public bool HasBenchmark { get; init; }
        public double? RefCornerTimeS { get; init; }
        public double? RefExitSpeedMs { get; init; }
        public double? RefTotalTimeS { get; init; }
        public double? CornerDeltaS { get; init; }
        public double? PredStraightDeltaS { get; init; }
        public double? PredTotalDeltaS { get; init; }
        public bool IsNewBestPredicted { get; init; }
        public bool IsLive { get; init; } = true;
    }

    public sealed class TurnCompleteEvent
    {
        public int TurnIndex { get; init; }
        public string TurnName { get; init; }
        public int LapNum { get; init; }
        public double CornerTimeS { get; init; }
        public double StraightTimeS { get; init; }
        public double TotalTimeS { get; init; }
        public double ExitSpeedMs { get; init; }
        public bool HasPrevBenchmark { get; init; }
        public double? ActualStraightDeltaS { get; init; }
        public double? ActualTotalDeltaS { get; init; }
        public bool BenchmarkUpdated { get; init; }
        public double BestTotalTimeS { get; init; }
        public bool IsLive { get; init; } = true;
    }

    public sealed class BenchmarkStore
    {
        private readonly Dictionary<int, TurnBenchmark> _benchmarks = new Dictionary<int, TurnBenchmark>();

        public double MaxSpeedMs { get; private set; }

        public TurnBenchmark Get(int turnIndex)
        {
            return _benchmarks.TryGetValue(turnIndex, out var bm) ? bm : null;
        }

        public void UpdateMaxSpeed(double speedMs)
        {
            if (double.IsFinite(speedMs) && speedMs > MaxSpeedMs)
                MaxSpeedMs = speedMs;
        }

        public bool MaybeUpdate(TurnBenchmark candidate)
        {
            if (!_benchmarks.TryGetValue(candidate.TurnIndex, out var current) ||
                candidate.TotalTimeS < current.TotalTimeS)
            {
                _benchmarks[candidate.TurnIndex] = candidate;
                return true;
            }
            return false;
        }

        public void LoadBenchmarks(IEnumerable<TurnBenchmark> items, double maxSpeedMs = 0.0)
        {
            if (items != null)
            {
                foreach (var item in items)
                    MaybeUpdate(item);
            }
            if (maxSpeedMs > MaxSpeedMs)
                MaxSpeedMs = maxSpeedMs;
        }

        public Dictionary<int, TurnBenchmark> AllBenchmarks()
        {
            return new Dictionary<int, TurnBenchmark>(_benchmarks);
        }

        public void Reset()
        {
            _benchmarks.Clear();
            MaxSpeedMs = 0.0;
        }
    }

    public sealed class LiveFeedbackEngine
    {
        private sealed class ActiveCorner
        {
            public int LapNum;
            public double TStart;
            public List<(double Dist, double Speed)> Samples = new List<(double, double)>();
            public List<(double Dist, double Time)> TimeSamples = new List<(double, double)>();
        }

        private sealed class ActiveStraight
        {
            public int LapNum;
            public double CornerTimeS;
            public double TExit;
            public double VExit;
            public List<(double Dist, double Speed)> Samples = new List<(double, double)>();
            public List<(double Dist, double Speed)> CornerSamples = new List<(double, double)>();
            public List<(double Dist, double Time)> TimeSamples = new List<(double, double)>();
            public List<(double Dist, double Time)> CornerTimeSamples = new List<(double, double)>();
        }

        public TrackData Track { get; }
        public TrackOrigin Origin { get; }
        public BenchmarkStore BenchmarkStore { get; }
        public double NewBestThresholdS { get; }

        public int LapNum { get; private set; } = 1;
        public double? CurrentDistM => _prevDist;

        private double? _prevDist;
        private double? _prevTimeS;
        private double? _prevSpeedMs;
        private readonly Dictionary<int, ActiveCorner> _activeCorners = new Dictionary<int, ActiveCorner>();
        private readonly Dictionary<int, ActiveStraight> _activeStraights = new Dictionary<int, ActiveStraight>();

        public LiveFeedbackEngine(
            TrackData track,
            TrackOrigin origin = null,
            BenchmarkStore benchmarkStore = null,
            double newBestThresholdS = -0.015)
        {
            Track = track ?? throw new ArgumentNullException(nameof(track));
            Origin = origin ?? track.Origin;
            BenchmarkStore = benchmarkStore ?? new BenchmarkStore();
            NewBestThresholdS = newBestThresholdS;
        }

        public static double PosMod(double a, double m)
        {
            if (m <= 0.0)
                return 0.0;
            double r = a % m;
            if (r < 0.0)
                r += m;
            return r;
        }

        public static double LinearInterp(double x, double[] xp, double[] fp)
        {
            int n = xp.Length;
            if (n == 0)
                return 0.0;
            if (n == 1 || x <= xp[0])
                return fp[0];
            if (x >= xp[n - 1])
                return fp[n - 1];

            int lo = 0;
            int hi = n - 1;
            while (hi - lo > 1)
            {
                int mid = (lo + hi) >> 1;
                if (xp[mid] <= x)
                    lo = mid;
                else
                    hi = mid;
            }

            double dx = xp[hi] - xp[lo];
            if (dx <= 0.0)
                return fp[lo];
            double t = (x - xp[lo]) / dx;
            return fp[lo] + t * (fp[hi] - fp[lo]);
        }

        public static double FitLinearSlope(double[] xs, double[] ys, int count)
        {
            if (count < 2)
                return 0.0;
            double sumX = 0.0;
            double sumY = 0.0;
            for (int i = 0; i < count; i++)
            {
                sumX += xs[i];
                sumY += ys[i];
            }
            double meanX = sumX / count;
            double meanY = sumY / count;
            double num = 0.0;
            double den = 0.0;
            for (int i = 0; i < count; i++)
            {
                double dx = xs[i] - meanX;
                num += dx * (ys[i] - meanY);
                den += dx * dx;
            }
            return den > 1e-12 ? (num / den) : 0.0;
        }

        public static double? ProjectToCenterline(
            double lat,
            double lon,
            TrackData track,
            double? prevDist = null)
        {
            if (!double.IsFinite(lat) || !double.IsFinite(lon))
                return null;
            if (lat == 0.0 && lon == 0.0)
                return null;
            if (lat < -90.0 || lat > 90.0 || lon < -180.0 || lon > 180.0)
                return null;

            if (track.RefLat.HasValue && track.RefLon.HasValue && track.MaxDistM > 0.0)
            {
                var (mLatRef, mLonRef) = TrackOrigin.Wgs84MetersPerDegree(track.RefLat.Value);
                double dLatM = (lat - track.RefLat.Value) * mLatRef;
                double dLonM = (lon - track.RefLon.Value) * mLonRef;
                if (dLatM * dLatM + dLonM * dLonM > track.MaxDistM * track.MaxDistM)
                    return null;
            }

            int nPts = track.ClLat.Length;
            if (nPts == 0)
                return null;

            double lapLen = track.LapLength;
            int idx = -1;

            if (prevDist.HasValue)
            {
                double bestLocalD2 = double.PositiveInfinity;
                int localBest = -1;
                for (int i = 0; i < nPts; i++)
                {
                    double fwd = PosMod(track.ClDist[i] - prevDist.Value, lapLen);
                    double bwd = PosMod(prevDist.Value - track.ClDist[i], lapLen);
                    double cdist = fwd < bwd ? fwd : bwd;
                    if (cdist <= 40.0)
                    {
                        double dLat = track.ClLat[i] - lat;
                        double dLon = (track.ClLon[i] - lon) * track.CosLatTrack;
                        double d2 = dLat * dLat + dLon * dLon;
                        if (d2 < bestLocalD2)
                        {
                            bestLocalD2 = d2;
                            localBest = i;
                        }
                    }
                }

                if (localBest >= 0)
                {
                    var (mLat, mLon) = TrackOrigin.Wgs84MetersPerDegree(lat);
                    double physM = Math.Sqrt(
                        Math.Pow((track.ClLat[localBest] - lat) * mLat, 2.0) +
                        Math.Pow((track.ClLon[localBest] - lon) * mLon, 2.0));
                    if (physM < 25.0)
                        idx = localBest;
                }
            }

            if (idx < 0)
            {
                double bestD2 = double.PositiveInfinity;
                for (int i = 0; i < nPts; i++)
                {
                    double dLat = track.ClLat[i] - lat;
                    double dLon = (track.ClLon[i] - lon) * track.CosLatTrack;
                    double d2 = dLat * dLat + dLon * dLon;
                    if (d2 < bestD2)
                    {
                        bestD2 = d2;
                        idx = i;
                    }
                }
            }

            int idxPrev = (idx + nPts - 1) % nPts;
            int idxNext = (idx + 1) % nPts;

            double latA = track.ClLat[idx];
            double lonA = track.ClLon[idx];
            double distA = track.ClDist[idx];

            double latPrev = track.ClLat[idxPrev];
            double lonPrev = track.ClLon[idxPrev];
            double distPrev = track.ClDist[idxPrev];

            double latNext = track.ClLat[idxNext];
            double lonNext = track.ClLon[idxNext];
            double distNext = track.ClDist[idxNext];

            double cosLat = Math.Cos(latA * (Math.PI / 180.0));
            double dLatP = lat - latA;
            double dLonP = (lon - lonA) * cosLat;

            double dLatNext = latNext - latA;
            double dLonNext = (lonNext - lonA) * cosLat;
            double len2Next = dLatNext * dLatNext + dLonNext * dLonNext;
            double tNext = len2Next > 1e-15 ? (dLatP * dLatNext + dLonP * dLonNext) / len2Next : 0.0;

            double dLatPrev = latPrev - latA;
            double dLonPrev = (lonPrev - lonA) * cosLat;
            double len2Prev = dLatPrev * dLatPrev + dLonPrev * dLonPrev;
            double tPrev = len2Prev > 1e-15 ? (dLatP * dLatPrev + dLonP * dLonPrev) / len2Prev : 0.0;

            double tNextClipped = Math.Min(0.5, Math.Max(-0.5, tNext));
            double tPrevClipped = Math.Min(0.5, Math.Max(-0.5, tPrev));

            double diffNext = PosMod(distNext - distA + 0.5 * lapLen, lapLen) - 0.5 * lapLen;
            double diffPrev = PosMod(distPrev - distA + 0.5 * lapLen, lapLen) - 0.5 * lapLen;

            double distIfNext = distA + tNextClipped * diffNext;
            double distIfPrev = distA + tPrevClipped * diffPrev;

            double interpolatedDist = tNext > tPrev ? distIfNext : distIfPrev;
            if (interpolatedDist >= lapLen)
                interpolatedDist = lapLen - 1e-3;

            double finalDist = PosMod(interpolatedDist, lapLen);
            return finalDist;
        }

        public static double EstimateStraightDeltaS(
            double exitSpeedMs,
            TurnBenchmark reference,
            double maxSessionSpeedMs)
        {
            double[] s = reference.StraightDistsM;
            double[] v = reference.StraightSpeedsMs;
            if (s.Length < 2 || s[s.Length - 1] <= 0.5)
                return 0.0;

            int endIdx = s.Length - 1;
            while (endIdx > 0)
            {
                double ds = s[endIdx] - s[endIdx - 1];
                if (ds <= 1e-3)
                {
                    endIdx--;
                    continue;
                }
                double decel = (v[endIdx] * v[endIdx] - v[endIdx - 1] * v[endIdx - 1]) / (2.0 * ds);
                if (decel < -2.5)
                    endIdx--;
                else
                    break;
            }

            int len = endIdx + 1;
            if (len < 2 || s[endIdx] <= 0.5)
                return 0.0;

            var sRef = new double[len];
            var vRef = new double[len];
            Array.Copy(s, sRef, len);
            Array.Copy(v, vRef, len);

            double c1 = 0.0;
            double totalS = sRef[len - 1] - sRef[0];
            if (totalS >= 6.0)
            {
                int nGrid = Math.Max(4, Math.Min(60, (int)(totalS / 2.0) + 1));
                var vMidValid = new double[nGrid - 1];
                var aGValid = new double[nGrid - 1];
                int validCount = 0;
                double minVMid = double.PositiveInfinity;
                double maxVMid = double.NegativeInfinity;

                double prevSg = sRef[0];
                double prevVg = LinearInterp(prevSg, sRef, vRef);
                for (int i = 1; i < nGrid; i++)
                {
                    double frac = (double)i / (nGrid - 1);
                    double sg = sRef[0] + frac * (sRef[len - 1] - sRef[0]);
                    double vg = LinearInterp(sg, sRef, vRef);
                    double dsG = sg - prevSg;
                    if (dsG > 1e-9)
                    {
                        double ag = (vg * vg - prevVg * prevVg) / (2.0 * dsG);
                        double vmid = 0.5 * (prevVg + vg);
                        if (ag > -2.0)
                        {
                            vMidValid[validCount] = vmid;
                            aGValid[validCount] = ag;
                            validCount++;
                            if (vmid < minVMid) minVMid = vmid;
                            if (vmid > maxVMid) maxVMid = vmid;
                        }
                    }
                    prevSg = sg;
                    prevVg = vg;
                }

                if (validCount >= 3 && (maxVMid - minVMid) > 0.5)
                {
                    double slope = FitLinearSlope(vMidValid, aGValid, validCount);
                    c1 = Math.Max(-0.8, Math.Min(0.0, slope));
                }
            }

            const double vFloor = 2.0;
            double maxVRef = 0.0;
            for (int i = 0; i < len; i++)
            {
                if (vRef[i] > maxVRef) maxVRef = vRef[i];
            }
            double vCap = Math.Max(maxSessionSpeedMs, Math.Max(exitSpeedMs, maxVRef));

            var vEst = new double[len];
            vEst[0] = Math.Min(vCap, Math.Max(vFloor, exitSpeedMs));
            for (int i = 0; i < len - 1; i++)
            {
                double dsi = sRef[i + 1] - sRef[i];
                if (dsi <= 1e-6)
                {
                    vEst[i + 1] = vEst[i];
                    continue;
                }
                double aRefI = (vRef[i + 1] * vRef[i + 1] - vRef[i] * vRef[i]) / (2.0 * dsi);
                double aI = aRefI + c1 * (vEst[i] - vRef[i]);
                double vNext = Math.Sqrt(Math.Max(vFloor * vFloor, vEst[i] * vEst[i] + 2.0 * aI * dsi));
                vEst[i + 1] = Math.Min(vCap, Math.Max(vFloor, vNext));
            }

            double deltaSum = 0.0;
            for (int i = 0; i < len - 1; i++)
            {
                double inv0 = (1.0 / vEst[i]) - (1.0 / Math.Max(vFloor, vRef[i]));
                double inv1 = (1.0 / vEst[i + 1]) - (1.0 / Math.Max(vFloor, vRef[i + 1]));
                deltaSum += 0.5 * (inv0 + inv1) * (sRef[i + 1] - sRef[i]);
            }
            return deltaSum;
        }

        private static double? InterpSegmentRefTime(
            double relM,
            double[] dists,
            double[] times,
            double[] speeds,
            double segLen,
            double totalTimeS)
        {
            if (dists.Length >= 2 && times.Length == dists.Length)
                return LinearInterp(relM, dists, times);

            if (dists.Length >= 2 && speeds.Length == dists.Length)
            {
                var cumT = new double[dists.Length];
                cumT[0] = 0.0;
                for (int i = 0; i < dists.Length - 1; i++)
                {
                    double ds = dists[i + 1] - dists[i];
                    double vMid = Math.Max(2.0, 0.5 * (speeds[i] + speeds[i + 1]));
                    cumT[i + 1] = cumT[i] + ds / vMid;
                }
                double lastT = cumT[cumT.Length - 1];
                if (lastT > 0.0 && totalTimeS > 0.0)
                {
                    double scale = totalTimeS / lastT;
                    for (int i = 0; i < cumT.Length; i++)
                        cumT[i] *= scale;
                }
                return LinearInterp(relM, dists, cumT);
            }

            if (segLen > 0.0)
            {
                double frac = Math.Max(0.0, Math.Min(segLen, relM)) / segLen;
                return frac * totalTimeS;
            }
            return null;
        }

        public void InvalidateActivePasses()
        {
            _activeCorners.Clear();
            _activeStraights.Clear();
        }

        public void ResetSession()
        {
            InvalidateActivePasses();
            BenchmarkStore.Reset();
            LapNum = 1;
            _prevDist = null;
            _prevTimeS = null;
            _prevSpeedMs = null;
        }

        private (double Lat, double Lon)? ToGps(double? x, double? z, double? lat, double? lon)
        {
            if (Origin != null && x.HasValue && z.HasValue && double.IsFinite(x.Value) && double.IsFinite(z.Value))
                return Origin.ToGps(x.Value, z.Value);
            if (lat.HasValue && lon.HasValue && double.IsFinite(lat.Value) && double.IsFinite(lon.Value))
                return (lat.Value, lon.Value);
            return null;
        }

        private TurnCompleteEvent FinalizeStraight(
            TurnDef turn,
            ActiveStraight straight,
            double tStraightEnd,
            bool isLive)
        {
            double straightTimeS = Math.Max(0.0, tStraightEnd - straight.TExit);
            double totalTimeS = straight.CornerTimeS + straightTimeS;

            var reference = BenchmarkStore.Get(turn.Index);
            bool hasPrev = reference != null;
            double? actualStraightDeltaS = reference != null ? straightTimeS - reference.StraightTimeS : (double?)null;
            double? actualTotalDeltaS = reference != null ? totalTimeS - reference.TotalTimeS : (double?)null;

            var sArr = new double[straight.Samples.Count];
            var vArr = new double[straight.Samples.Count];
            for (int i = 0; i < straight.Samples.Count; i++)
            {
                sArr[i] = straight.Samples[i].Dist;
                vArr[i] = straight.Samples[i].Speed;
            }

            var csArr = new double[straight.CornerSamples.Count];
            var cvArr = new double[straight.CornerSamples.Count];
            for (int i = 0; i < straight.CornerSamples.Count; i++)
            {
                csArr[i] = straight.CornerSamples[i].Dist;
                cvArr[i] = straight.CornerSamples[i].Speed;
            }

            double[] tArr = Array.Empty<double>();
            if (straight.TimeSamples.Count > 0 && straight.TimeSamples.Count == straight.Samples.Count)
            {
                tArr = new double[straight.TimeSamples.Count];
                for (int i = 0; i < straight.TimeSamples.Count; i++)
                    tArr[i] = straight.TimeSamples[i].Time;
            }

            double[] ctArr = Array.Empty<double>();
            if (straight.CornerTimeSamples.Count > 0 && straight.CornerTimeSamples.Count == straight.CornerSamples.Count)
            {
                ctArr = new double[straight.CornerTimeSamples.Count];
                for (int i = 0; i < straight.CornerTimeSamples.Count; i++)
                    ctArr[i] = straight.CornerTimeSamples[i].Time;
            }

            var candidate = new TurnBenchmark
            {
                TurnIndex = turn.Index,
                TurnName = turn.Name,
                LapNum = straight.LapNum,
                CornerTimeS = straight.CornerTimeS,
                StraightTimeS = straightTimeS,
                TotalTimeS = totalTimeS,
                ExitSpeedMs = straight.VExit,
                StraightDistsM = sArr,
                StraightSpeedsMs = vArr,
                CornerDistsM = csArr,
                CornerSpeedsMs = cvArr,
                CornerTimesS = ctArr,
                StraightTimesS = tArr,
            };

            bool updated = BenchmarkStore.MaybeUpdate(candidate);
            var best = BenchmarkStore.Get(turn.Index);
            double bestTotal = best != null ? best.TotalTimeS : totalTimeS;

            return new TurnCompleteEvent
            {
                TurnIndex = turn.Index,
                TurnName = turn.Name,
                LapNum = straight.LapNum,
                CornerTimeS = straight.CornerTimeS,
                StraightTimeS = straightTimeS,
                TotalTimeS = totalTimeS,
                ExitSpeedMs = straight.VExit,
                HasPrevBenchmark = hasPrev,
                ActualStraightDeltaS = actualStraightDeltaS,
                ActualTotalDeltaS = actualTotalDeltaS,
                BenchmarkUpdated = updated,
                BestTotalTimeS = bestTotal,
                IsLive = isLive,
            };
        }

        private (TurnExitEvent Exit, TurnCompleteEvent Complete) HandleCornerExit(
            TurnDef turn,
            ActiveCorner corner,
            double tCross,
            double vCross,
            bool isLive)
        {
            double cornerTimeS = Math.Max(0.0, tCross - corner.TStart);
            var reference = BenchmarkStore.Get(turn.Index);

            TurnExitEvent exitEvent;
            if (reference != null)
            {
                double cornerDeltaS = cornerTimeS - reference.CornerTimeS;
                double predStraightDeltaS = turn.StraightLength > 0.0
                    ? EstimateStraightDeltaS(vCross, reference, BenchmarkStore.MaxSpeedMs)
                    : 0.0;
                double predTotalDeltaS = cornerDeltaS + predStraightDeltaS;

                exitEvent = new TurnExitEvent
                {
                    TurnIndex = turn.Index,
                    TurnName = turn.Name,
                    LapNum = corner.LapNum,
                    CornerTimeS = cornerTimeS,
                    ExitSpeedMs = vCross,
                    HasBenchmark = true,
                    RefCornerTimeS = reference.CornerTimeS,
                    RefExitSpeedMs = reference.ExitSpeedMs,
                    RefTotalTimeS = reference.TotalTimeS,
                    CornerDeltaS = cornerDeltaS,
                    PredStraightDeltaS = predStraightDeltaS,
                    PredTotalDeltaS = predTotalDeltaS,
                    IsNewBestPredicted = predTotalDeltaS < NewBestThresholdS,
                    IsLive = isLive,
                };
            }
            else
            {
                exitEvent = new TurnExitEvent
                {
                    TurnIndex = turn.Index,
                    TurnName = turn.Name,
                    LapNum = corner.LapNum,
                    CornerTimeS = cornerTimeS,
                    ExitSpeedMs = vCross,
                    HasBenchmark = false,
                    IsLive = isLive,
                };
            }

            var cornerSamples = new List<(double Dist, double Speed)>(corner.Samples);
            var cornerTimeSamples = new List<(double Dist, double Time)>(corner.TimeSamples);
            if (turn.CornerLength > 0.0)
            {
                if (cornerSamples.Count == 0 || turn.CornerLength > cornerSamples[cornerSamples.Count - 1].Dist + 1e-4)
                {
                    cornerSamples.Add((turn.CornerLength, vCross));
                    cornerTimeSamples.Add((turn.CornerLength, cornerTimeS));
                }
            }

            var straight = new ActiveStraight
            {
                LapNum = corner.LapNum,
                CornerTimeS = cornerTimeS,
                TExit = tCross,
                VExit = vCross,
                Samples = new List<(double, double)> { (0.0, vCross) },
                CornerSamples = cornerSamples,
                TimeSamples = new List<(double, double)> { (0.0, 0.0) },
                CornerTimeSamples = cornerTimeSamples,
            };

            if (turn.StraightLength <= 0.0)
            {
                var comp = FinalizeStraight(turn, straight, tCross, isLive);
                return (exitEvent, comp);
            }

            _activeStraights[turn.Index] = straight;
            return (exitEvent, null);
        }

        public (List<TurnExitEvent> Exits, List<TurnCompleteEvent> Completes) ProcessSample(
            double timeS,
            double? x = null,
            double? z = null,
            double? lat = null,
            double? lon = null,
            double? speedMs = null,
            bool isLive = true)
        {
            var emptyExits = new List<TurnExitEvent>();
            var emptyCompletes = new List<TurnCompleteEvent>();

            if (!double.IsFinite(timeS))
                return (emptyExits, emptyCompletes);
            if (_prevTimeS.HasValue && timeS <= _prevTimeS.Value)
                return (emptyExits, emptyCompletes);

            var coords = ToGps(x, z, lat, lon);
            if (!coords.HasValue || !speedMs.HasValue || !double.IsFinite(speedMs.Value))
            {
                InvalidateActivePasses();
                _prevDist = null;
                _prevTimeS = timeS;
                _prevSpeedMs = null;
                return (emptyExits, emptyCompletes);
            }

            double speedVal = Math.Max(0.0, speedMs.Value);
            BenchmarkStore.UpdateMaxSpeed(speedVal);

            double? currDistOpt = ProjectToCenterline(coords.Value.Lat, coords.Value.Lon, Track, _prevDist);
            if (!currDistOpt.HasValue)
            {
                InvalidateActivePasses();
                _prevDist = null;
                _prevTimeS = timeS;
                _prevSpeedMs = speedVal;
                return (emptyExits, emptyCompletes);
            }

            double currDist = currDistOpt.Value;
            if (!_prevDist.HasValue || !_prevTimeS.HasValue || !_prevSpeedMs.HasValue)
            {
                _prevDist = currDist;
                _prevTimeS = timeS;
                _prevSpeedMs = speedVal;
                return (emptyExits, emptyCompletes);
            }

            double lapLen = Track.LapLength;
            double dt = timeS - _prevTimeS.Value;
            double prevDist = _prevDist.Value;
            double stepM = PosMod(currDist - prevDist, lapLen);
            double maxStep = Math.Max(25.0, 0.4 * lapLen);

            if (speedVal < 1.5 || dt > 2.0)
            {
                InvalidateActivePasses();
                _prevDist = currDist;
                _prevTimeS = timeS;
                _prevSpeedMs = speedVal;
                return (emptyExits, emptyCompletes);
            }

            if (stepM > maxStep)
            {
                if ((lapLen - stepM) <= 2.0)
                {
                    _prevTimeS = timeS;
                    _prevSpeedMs = speedVal;
                    return (emptyExits, emptyCompletes);
                }
                InvalidateActivePasses();
                _prevDist = currDist;
                _prevTimeS = timeS;
                _prevSpeedMs = speedVal;
                return (emptyExits, emptyCompletes);
            }

            bool crossedSf = (currDist - prevDist) < -0.5 * lapLen;
            double sfOffset = crossedSf ? PosMod(lapLen - prevDist, lapLen) : lapLen + 1.0;
            int oldLap = LapNum;
            if (crossedSf)
                LapNum++;

            var crossings = new List<(double Offset, int PhaseOrder, int TurnIdx, string Kind)>();
            if (stepM > 0.0)
            {
                for (int i = 0; i < Track.Turns.Count; i++)
                {
                    var turn = Track.Turns[i];
                    if (turn.StraightLength > 0.0)
                    {
                        double offSe = PosMod(turn.StraightEnd - prevDist, lapLen);
                        if (offSe > 0.0 && offSe <= stepM)
                            crossings.Add((offSe, 0, turn.Index, "straight_end"));
                    }

                    double offCs = PosMod(turn.CornerStart - prevDist, lapLen);
                    if (offCs > 0.0 && offCs <= stepM)
                        crossings.Add((offCs, 1, turn.Index, "corner_start"));

                    double offCe = PosMod(turn.CornerEnd - prevDist, lapLen);
                    if (offCe > 0.0 && offCe <= stepM)
                        crossings.Add((offCe, 2, turn.Index, "corner_end"));
                }
            }

            crossings.Sort((a, b) =>
            {
                int cmp = a.Offset.CompareTo(b.Offset);
                if (cmp != 0) return cmp;
                cmp = a.PhaseOrder.CompareTo(b.PhaseOrder);
                return cmp != 0 ? cmp : a.TurnIdx.CompareTo(b.TurnIdx);
            });

            var exitEvents = new List<TurnExitEvent>();
            var completeEvents = new List<TurnCompleteEvent>();
            double prevT = _prevTimeS.Value;
            double prevV = _prevSpeedMs.Value;

            foreach (var (offset, _, turnIdx, kind) in crossings)
            {
                double alpha = offset / stepM;
                double tCross = prevT + alpha * dt;
                double vCross = prevV + alpha * (speedVal - prevV);
                var turn = Track.Turns[turnIdx];

                if (kind == "straight_end")
                {
                    if (_activeStraights.TryGetValue(turnIdx, out var straight))
                    {
                        _activeStraights.Remove(turnIdx);
                        straight.Samples.Add((turn.StraightLength, vCross));
                        straight.TimeSamples.Add((turn.StraightLength, Math.Max(0.0, tCross - straight.TExit)));
                        completeEvents.Add(FinalizeStraight(turn, straight, tCross, isLive));
                    }
                }
                else if (kind == "corner_start")
                {
                    int crossLap = (crossedSf && offset >= sfOffset) ? oldLap + 1 : oldLap;
                    _activeCorners[turnIdx] = new ActiveCorner
                    {
                        LapNum = crossLap,
                        TStart = tCross,
                        Samples = new List<(double, double)> { (0.0, vCross) },
                        TimeSamples = new List<(double, double)> { (0.0, 0.0) },
                    };
                }
                else if (kind == "corner_end")
                {
                    if (_activeCorners.TryGetValue(turnIdx, out var corner))
                    {
                        _activeCorners.Remove(turnIdx);
                        var (exitEv, compEv) = HandleCornerExit(turn, corner, tCross, vCross, isLive);
                        exitEvents.Add(exitEv);
                        if (compEv != null)
                            completeEvents.Add(compEv);
                    }
                }
            }

            foreach (var kvp in _activeCorners)
            {
                var turn = Track.Turns[kvp.Key];
                var corner = kvp.Value;
                double relC = PosMod(currDist - turn.CornerStart, lapLen);
                if (relC > 0.0 && relC < turn.CornerLength)
                {
                    if (corner.Samples.Count == 0 || relC > corner.Samples[corner.Samples.Count - 1].Dist + 1e-4)
                    {
                        corner.Samples.Add((relC, speedVal));
                        corner.TimeSamples.Add((relC, Math.Max(0.0, timeS - corner.TStart)));
                    }
                }
            }

            foreach (var kvp in _activeStraights)
            {
                var turn = Track.Turns[kvp.Key];
                var straight = kvp.Value;
                double relS = PosMod(currDist - turn.CornerEnd, lapLen);
                if (relS > 0.0 && relS < turn.StraightLength)
                {
                    if (straight.Samples.Count == 0 || relS > straight.Samples[straight.Samples.Count - 1].Dist + 1e-4)
                    {
                        straight.Samples.Add((relS, speedVal));
                        straight.TimeSamples.Add((relS, Math.Max(0.0, timeS - straight.TExit)));
                    }
                }
            }

            _prevDist = currDist;
            _prevTimeS = timeS;
            _prevSpeedMs = speedVal;
            return (exitEvents, completeEvents);
        }

        public Dictionary<int, double> ComputeLiveTurnDeltas()
        {
            var live = new Dictionary<int, double>();
            if (!_prevDist.HasValue || !_prevTimeS.HasValue)
                return live;

            double currDist = _prevDist.Value;
            double currT = _prevTimeS.Value;
            double lapLen = Track.LapLength;

            foreach (var kvp in _activeCorners)
            {
                int turnIdx = kvp.Key;
                var corner = kvp.Value;
                var reference = BenchmarkStore.Get(turnIdx);
                if (reference == null)
                    continue;
                var turn = Track.Turns[turnIdx];
                double relC = PosMod(currDist - turn.CornerStart, lapLen);
                if (relC >= 0.0 && relC <= turn.CornerLength)
                {
                    double? refC = InterpSegmentRefTime(
                        relC,
                        reference.CornerDistsM,
                        reference.CornerTimesS,
                        reference.CornerSpeedsMs,
                        turn.CornerLength,
                        reference.CornerTimeS);
                    if (refC.HasValue)
                        live[turnIdx] = Math.Max(0.0, currT - corner.TStart) - refC.Value;
                }
            }

            foreach (var kvp in _activeStraights)
            {
                int turnIdx = kvp.Key;
                var straight = kvp.Value;
                var reference = BenchmarkStore.Get(turnIdx);
                if (reference == null)
                    continue;
                var turn = Track.Turns[turnIdx];
                double relS = PosMod(currDist - turn.CornerEnd, lapLen);
                if (relS >= 0.0 && relS <= turn.StraightLength)
                {
                    double? refS = InterpSegmentRefTime(
                        relS,
                        reference.StraightDistsM,
                        reference.StraightTimesS,
                        reference.StraightSpeedsMs,
                        turn.StraightLength,
                        reference.StraightTimeS);
                    if (refS.HasValue)
                    {
                        double elapsedSeg = straight.CornerTimeS + Math.Max(0.0, currT - straight.TExit);
                        live[turnIdx] = elapsedSeg - (reference.CornerTimeS + refS.Value);
                    }
                }
            }

            return live;
        }
    }
}
