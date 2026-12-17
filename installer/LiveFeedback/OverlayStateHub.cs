using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;

namespace BrBrDbTelemetry.LiveFeedback
{
    public sealed class BestLapRecord
    {
        public double LapTimeS { get; init; }
        public double[] SpeedKmh { get; init; } = Array.Empty<double>();
        public double[] ElapsedS { get; init; } = Array.Empty<double>();
    }

    internal sealed class TurnTimeEntry
    {
        public double? LastS { get; set; }
        public double? BestS { get; set; }
        public double? DeltaS { get; set; }
        public string Kind { get; set; }
        public bool? Live { get; set; }

        public TurnTimeEntry Clone() => new TurnTimeEntry
        {
            LastS = LastS,
            BestS = BestS,
            DeltaS = DeltaS,
            Kind = Kind,
            Live = Live,
        };
    }

    internal sealed class SegmentInfo
    {
        public int TurnIndex { get; set; }
        public string TurnName { get; set; }
        public string Phase { get; set; }
        public double? BestS { get; set; }
        public double? DeltaS { get; set; }
        public string DeltaKind { get; set; }
        public double ExitKmh { get; set; }
        public double? ExitDiffKmh { get; set; }

        public SegmentInfo Clone() => new SegmentInfo
        {
            TurnIndex = TurnIndex,
            TurnName = TurnName,
            Phase = Phase,
            BestS = BestS,
            DeltaS = DeltaS,
            DeltaKind = DeltaKind,
            ExitKmh = ExitKmh,
            ExitDiffKmh = ExitDiffKmh,
        };
    }

    public sealed class OverlayStateHub
    {
        public const double TickMinIntervalS = 0.016;
        public const double GazeStaleTimeoutS = 0.60;
        public const int ClientQueueMax = 128;

        private static readonly string CachedOverlayHtml = LoadEmbeddedOverlayHtml();

        private readonly object _lock = new object();
        private readonly List<Channel<string>> _clients = new List<Channel<string>>();

        private TrackData _track;
        private double[] _gridDistsM = Array.Empty<double>();
        private int _numBins = 400;

        private List<double?> _currLapSpeed = new List<double?>();
        private List<double?> _currLapElapsed = new List<double?>();
        private BestLapRecord _bestLap;
        private List<double?> _bestTurnsSpeed;
        private double? _lastLapS;
        private int _lapNum = 1;

        private double? _prevDist;
        private double? _prevTimeS;
        private double? _prevSpeedMs;
        private int? _prevBinIdx;
        private double? _lapStartT;
        private bool _lapValid;

        private double _currSpeedKmh;
        private double? _currDistM;
        private double? _currLapTimeS;
        private double? _currLapDeltaS;
        private double _throttlePct;
        private double _brakePct;
        private double _clutchPct;
        private double? _steeringDeg;
        private readonly double?[] _slidePct = new double?[4];

        private SegmentInfo _segment;
        private readonly Dictionary<string, double> _turnDeltas = new Dictionary<string, double>();
        private readonly Dictionary<string, double> _liveTurnDeltas = new Dictionary<string, double>();
        private readonly Dictionary<string, double> _turnBests = new Dictionary<string, double>();
        private readonly Dictionary<string, TurnTimeEntry> _turnTimes = new Dictionary<string, TurnTimeEntry>();

        private double? _gazeX;
        private double? _gazeY;
        private bool _gazeValid;
        private double _gazeMono;

        private readonly List<(int BinIdx, double Speed)> _pendingBins = new List<(int, double)>();
        private bool _pendingLapReset;
        private double _lastTickMono;

        public static string OverlayHtml => CachedOverlayHtml;

        private static double NowMonotonic() =>
            (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;

        private static string LoadEmbeddedOverlayHtml()
        {
            var asm = typeof(OverlayStateHub).Assembly;
            const string resourceName = "BrBrDbTelemetry.LiveFeedback.overlay.html";
            using Stream stream = asm.GetManifestResourceStream(resourceName);
            if (stream == null)
                throw new InvalidOperationException($"Embedded resource '{resourceName}' not found.");
            using var reader = new StreamReader(stream, Encoding.UTF8);
            return reader.ReadToEnd();
        }

        public static double[] FillMissingBins(IReadOnlyList<double?> values)
        {
            int n = values.Count;
            if (n == 0)
                return null;

            var validIdx = new List<int>();
            for (int i = 0; i < n; i++)
            {
                double? v = values[i];
                if (v.HasValue && double.IsFinite(v.Value))
                    validIdx.Add(i);
            }

            if (validIdx.Count < Math.Max(4, (int)(0.85 * n)))
                return null;

            var xp = new double[validIdx.Count];
            var fp = new double[validIdx.Count];
            for (int i = 0; i < validIdx.Count; i++)
            {
                xp[i] = validIdx[i];
                fp[i] = values[validIdx[i]].Value;
            }

            var result = new double[n];
            for (int i = 0; i < n; i++)
                result[i] = LiveFeedbackEngine.LinearInterp(i, xp, fp);
            return result;
        }

        public static List<double?> BuildBestTurnsSpeedGrid(
            TrackData track,
            double[] gridDistsM,
            IReadOnlyDictionary<int, TurnBenchmark> benchmarks)
        {
            int n = gridDistsM.Length;
            var outList = new List<double?>(n);
            for (int i = 0; i < n; i++)
                outList.Add(null);

            double lapLen = track.LapLength;
            if (n == 0 || lapLen <= 0.0)
                return outList;

            foreach (var turn in track.Turns)
            {
                if (!benchmarks.TryGetValue(turn.Index, out var bm) || bm == null)
                    continue;

                var pairs = new List<(double S, double V)>();
                if (bm.CornerDistsM.Length > 0 && bm.CornerSpeedsMs.Length == bm.CornerDistsM.Length)
                {
                    for (int i = 0; i < bm.CornerDistsM.Length; i++)
                    {
                        double dVal = bm.CornerDistsM[i];
                        double vVal = bm.CornerSpeedsMs[i];
                        if (double.IsFinite(dVal) && double.IsFinite(vVal))
                            pairs.Add((dVal, Math.Max(0.0, vVal * 3.6)));
                    }
                }

                if (bm.StraightDistsM.Length > 0 && bm.StraightSpeedsMs.Length == bm.StraightDistsM.Length)
                {
                    for (int i = 0; i < bm.StraightDistsM.Length; i++)
                    {
                        double dVal = bm.StraightDistsM[i];
                        double vVal = bm.StraightSpeedsMs[i];
                        if (double.IsFinite(dVal) && double.IsFinite(vVal))
                            pairs.Add((turn.CornerLength + dVal, Math.Max(0.0, vVal * 3.6)));
                    }
                }

                if (pairs.Count < 2)
                    continue;

                pairs.Sort((a, b) => a.S.CompareTo(b.S));
                var monoS = new List<double>(pairs.Count);
                var monoV = new List<double>(pairs.Count);
                foreach (var (sVal, vVal) in pairs)
                {
                    if (monoS.Count == 0 || sVal > monoS[monoS.Count - 1] + 1e-4)
                    {
                        monoS.Add(sVal);
                        monoV.Add(vVal);
                    }
                    else
                    {
                        monoV[monoV.Count - 1] = vVal;
                    }
                }

                if (monoS.Count < 2)
                    continue;

                double[] sArr = monoS.ToArray();
                double[] vArr = monoV.ToArray();
                double segLen = turn.CornerLength + turn.StraightLength;
                double sMin = sArr[0];
                double sMax = Math.Min(segLen, sArr[sArr.Length - 1]);
                if (sMax <= sMin)
                    continue;

                for (int idx = 0; idx < n; idx++)
                {
                    double relU = LiveFeedbackEngine.PosMod(gridDistsM[idx] - turn.CornerStart, lapLen);
                    if (relU >= sMin && relU <= sMax)
                    {
                        double interpV = LiveFeedbackEngine.LinearInterp(relU, sArr, vArr);
                        outList[idx] = Math.Round(interpV, 2);
                    }
                }
            }

            return outList;
        }

        public (Channel<string> Queue, string InitJson) RegisterClient()
        {
            var ch = Channel.CreateBounded<string>(new BoundedChannelOptions(ClientQueueMax)
            {
                FullMode = BoundedChannelFullMode.DropOldest,
                SingleReader = true,
                SingleWriter = false,
            });

            string initJson;
            lock (_lock)
            {
                initJson = SerializeInitLocked();
                _clients.Add(ch);
            }
            return (ch, initJson);
        }

        public void UnregisterClient(Channel<string> ch)
        {
            lock (_lock)
            {
                _clients.Remove(ch);
            }
        }

        public void CloseAllClients()
        {
            List<Channel<string>> snapshot;
            lock (_lock)
            {
                snapshot = new List<Channel<string>>(_clients);
                _clients.Clear();
            }
            foreach (var ch in snapshot)
            {
                ch.Writer.TryComplete();
            }
        }

        private void BroadcastLocked(string rawJson)
        {
            if (_clients.Count == 0)
                return;
            for (int i = _clients.Count - 1; i >= 0; i--)
            {
                _clients[i].Writer.TryWrite(rawJson);
            }
        }

        public void SetTrack(TrackData track)
        {
            lock (_lock)
            {
                _track = track;
                _bestLap = null;
                _bestTurnsSpeed = null;
                _lastLapS = null;
                _lapNum = 1;
                _prevDist = null;
                _prevTimeS = null;
                _prevSpeedMs = null;
                _prevBinIdx = null;
                _lapStartT = null;
                _lapValid = false;
                _currDistM = null;
                _currSpeedKmh = 0.0;
                _currLapTimeS = null;
                _currLapDeltaS = null;
                _steeringDeg = null;
                Array.Clear(_slidePct, 0, _slidePct.Length);
                _segment = null;
                _turnDeltas.Clear();
                _liveTurnDeltas.Clear();
                _turnBests.Clear();
                _turnTimes.Clear();
                _pendingBins.Clear();
                _pendingLapReset = false;

                if (track != null)
                {
                    int nBins = Math.Min(500, Math.Max(200, (int)Math.Round(track.LapLength / 2.0)));
                    _numBins = nBins;
                    _gridDistsM = new double[nBins];
                    for (int i = 0; i < nBins; i++)
                        _gridDistsM[i] = track.LapLength * i / nBins;
                    _currLapSpeed = new List<double?>(nBins);
                    _currLapElapsed = new List<double?>(nBins);
                    for (int i = 0; i < nBins; i++)
                    {
                        _currLapSpeed.Add(null);
                        _currLapElapsed.Add(null);
                    }
                }
                else
                {
                    _numBins = 400;
                    _gridDistsM = Array.Empty<double>();
                    _currLapSpeed = new List<double?>();
                    _currLapElapsed = new List<double?>();
                }

                BroadcastLocked(SerializeTrackMessageLocked());
            }
        }

        public void ResetBenchmarks()
        {
            lock (_lock)
            {
                _bestLap = null;
                _bestTurnsSpeed = null;
                _lastLapS = null;
                _currLapSpeed = _track != null ? CreateNullList(_numBins) : new List<double?>();
                _currLapElapsed = _track != null ? CreateNullList(_numBins) : new List<double?>();
                _prevBinIdx = null;
                _lapStartT = null;
                _lapValid = false;
                _currLapTimeS = null;
                _currLapDeltaS = null;
                _segment = null;
                _turnDeltas.Clear();
                _liveTurnDeltas.Clear();
                _turnBests.Clear();
                _turnTimes.Clear();
                _pendingBins.Clear();
                _pendingLapReset = false;
                BroadcastLocked("{\"type\":\"reset\"}");
            }
        }

        private static List<double?> CreateNullList(int count)
        {
            var list = new List<double?>(count);
            for (int i = 0; i < count; i++)
                list.Add(null);
            return list;
        }

        public void OnGazeSample(double? gazeX, double? gazeY, bool gazeValid, bool isLive = true)
        {
            double nowMono = NowMonotonic();
            lock (_lock)
            {
                bool prevValid = _gazeValid;
                if (gazeValid && gazeX.HasValue && gazeY.HasValue &&
                    double.IsFinite(gazeX.Value) && double.IsFinite(gazeY.Value))
                {
                    _gazeX = gazeX.Value;
                    _gazeY = gazeY.Value;
                    _gazeValid = true;
                    _gazeMono = nowMono;
                }
                else
                {
                    _gazeX = null;
                    _gazeY = null;
                    _gazeValid = false;
                    _gazeMono = nowMono;
                }

                if (isLive && (prevValid != _gazeValid || (nowMono - _lastTickMono) >= TickMinIntervalS))
                {
                    BroadcastLocked(SerializeTickLocked(nowMono));
                }
            }
        }

        private void RecordBinRangeLocked(int startBin, int endBin, double speedKmh, double? elapsedS)
        {
            int n = _numBins;
            if (n <= 0)
                return;
            int startB = Math.Max(0, Math.Min(n - 1, startBin));
            int endB = Math.Max(0, Math.Min(n - 1, endBin));
            double spdRounded = Math.Round(speedKmh, 2);

            if (startB <= endB && (endB - startB) <= 24)
            {
                double? prevV = _currLapSpeed[startB];
                double? prevT = _currLapElapsed[startB];
                int span = Math.Max(1, endB - startB);
                for (int b = startB; b <= endB; b++)
                {
                    double frac = (double)(b - startB) / span;
                    double vInterp = (prevV.HasValue && endB > startB)
                        ? prevV.Value + frac * (spdRounded - prevV.Value)
                        : spdRounded;
                    double vR = Math.Round(vInterp, 2);
                    _currLapSpeed[b] = vR;
                    _pendingBins.Add((b, vR));
                    if (elapsedS.HasValue)
                    {
                        double tInterp = (prevT.HasValue && endB > startB)
                            ? prevT.Value + frac * (elapsedS.Value - prevT.Value)
                            : elapsedS.Value;
                        _currLapElapsed[b] = tInterp;
                    }
                }
            }
            else
            {
                _currLapSpeed[endB] = spdRounded;
                _pendingBins.Add((endB, spdRounded));
                if (elapsedS.HasValue)
                    _currLapElapsed[endB] = elapsedS.Value;
            }
        }

        private void PromoteCompletedLapLocked(double lapTimeS)
        {
            if (lapTimeS <= 2.0 || _track == null)
                return;
            _lastLapS = lapTimeS;
            double[] speedArr = FillMissingBins(_currLapSpeed);
            double[] elapsedArr = FillMissingBins(_currLapElapsed);
            if (speedArr == null || elapsedArr == null)
                return;

            for (int i = 0; i < elapsedArr.Length; i++)
                elapsedArr[i] = Math.Max(0.0, Math.Min(lapTimeS, elapsedArr[i]));

            if (_bestLap == null || lapTimeS < _bestLap.LapTimeS)
            {
                _bestLap = new BestLapRecord
                {
                    LapTimeS = lapTimeS,
                    SpeedKmh = speedArr,
                    ElapsedS = elapsedArr,
                };
                BroadcastLocked(SerializeBestLapLocked(lapTimeS, speedArr));
            }
        }

        private double? InterpBestLapTimeLocked(double currDistM, double lapLen)
        {
            if (_bestLap == null || _gridDistsM.Length == 0)
                return null;
            double lastD = _gridDistsM[_gridDistsM.Length - 1];
            if (currDistM > lastD && lapLen > lastD)
            {
                double tLast = _bestLap.ElapsedS[_bestLap.ElapsedS.Length - 1];
                double frac = Math.Min(1.0, (currDistM - lastD) / (lapLen - lastD));
                return tLast + frac * (_bestLap.LapTimeS - tLast);
            }
            return LiveFeedbackEngine.LinearInterp(currDistM, _gridDistsM, _bestLap.ElapsedS);
        }

        public void OnVehicleSample(
            double timeS,
            double? currDistM,
            double? speedMs,
            double? throttlePct,
            double? brakePct,
            double? clutchPct,
            int lapNum,
            IReadOnlyList<TurnExitEvent> exitEvents,
            IReadOnlyList<TurnCompleteEvent> completeEvents,
            BenchmarkStore benchmarkStore,
            bool isLive = true,
            double? steeringDeg = null,
            double? slideFlPct = null,
            double? slideFrPct = null,
            double? slideRlPct = null,
            double? slideRrPct = null,
            IReadOnlyDictionary<int, double> liveTurnDeltas = null)
        {
            double nowMono = NowMonotonic();
            lock (_lock)
            {
                if (throttlePct.HasValue && double.IsFinite(throttlePct.Value))
                    _throttlePct = Math.Max(0.0, Math.Min(100.0, throttlePct.Value));
                if (brakePct.HasValue && double.IsFinite(brakePct.Value))
                    _brakePct = Math.Max(0.0, Math.Min(100.0, brakePct.Value));
                if (clutchPct.HasValue && double.IsFinite(clutchPct.Value))
                    _clutchPct = Math.Max(0.0, Math.Min(100.0, clutchPct.Value));
                if (steeringDeg.HasValue && double.IsFinite(steeringDeg.Value))
                    _steeringDeg = steeringDeg.Value;

                double?[] slides = { slideFlPct, slideFrPct, slideRlPct, slideRrPct };
                for (int i = 0; i < 4; i++)
                {
                    if (slides[i].HasValue && double.IsFinite(slides[i].Value))
                        _slidePct[i] = Math.Max(0.0, Math.Min(100.0, slides[i].Value));
                }

                if (liveTurnDeltas != null)
                {
                    _liveTurnDeltas.Clear();
                    foreach (var kvp in liveTurnDeltas)
                    {
                        if (double.IsFinite(kvp.Value))
                            _liveTurnDeltas[kvp.Key.ToString()] = Math.Round(kvp.Value, 4);
                    }
                }

                _lapNum = Math.Max(1, lapNum);
                var track = _track;

                if (track == null || !currDistM.HasValue || !speedMs.HasValue ||
                    !double.IsFinite(timeS) || !double.IsFinite(currDistM.Value) || !double.IsFinite(speedMs.Value))
                {
                    _lapValid = false;
                    _lapStartT = null;
                    _prevDist = null;
                    _prevBinIdx = null;
                    _currDistM = null;
                    _currLapTimeS = null;
                    _currLapDeltaS = null;
                    if (speedMs.HasValue && double.IsFinite(speedMs.Value))
                        _currSpeedKmh = Math.Max(0.0, speedMs.Value) * 3.6;
                }
                else
                {
                    double lapLen = track.LapLength;
                    double speedVal = Math.Max(0.0, speedMs.Value);
                    double speedKmh = speedVal * 3.6;
                    _currSpeedKmh = speedKmh;
                    _currDistM = currDistM.Value;
                    int binIdx = Math.Min(_numBins - 1, Math.Max(0, (int)((currDistM.Value / lapLen) * _numBins)));

                    if (!_prevDist.HasValue || !_prevTimeS.HasValue || !_prevSpeedMs.HasValue)
                    {
                        _prevDist = currDistM.Value;
                        _prevTimeS = timeS;
                        _prevSpeedMs = speedVal;
                        _prevBinIdx = binIdx;
                        _lapValid = false;
                        _lapStartT = null;
                    }
                    else
                    {
                        double dt = timeS - _prevTimeS.Value;
                        if (dt > 0.0)
                        {
                            double stepM = LiveFeedbackEngine.PosMod(currDistM.Value - _prevDist.Value, lapLen);
                            double maxStep = Math.Max(25.0, 0.4 * lapLen);

                            if (dt > 2.0)
                            {
                                _lapValid = false;
                                _lapStartT = null;
                                _prevDist = currDistM.Value;
                                _prevTimeS = timeS;
                                _prevSpeedMs = speedVal;
                                _prevBinIdx = binIdx;
                                _currLapTimeS = null;
                                _currLapDeltaS = null;
                            }
                            else if (speedVal < 1.5)
                            {
                                _lapValid = false;
                                double? elapsedNow = _lapStartT.HasValue ? (timeS - _lapStartT.Value) : (double?)null;
                                _currLapTimeS = elapsedNow;
                                double? refT = InterpBestLapTimeLocked(currDistM.Value, lapLen);
                                _currLapDeltaS = (elapsedNow.HasValue && refT.HasValue) ? (elapsedNow.Value - refT.Value) : (double?)null;
                                _prevDist = currDistM.Value;
                                _prevTimeS = timeS;
                                _prevSpeedMs = speedVal;
                                _prevBinIdx = binIdx;
                            }
                            else if (stepM > maxStep)
                            {
                                if ((lapLen - stepM) <= 2.0)
                                {
                                    _prevTimeS = timeS;
                                    _prevSpeedMs = speedVal;
                                }
                                else
                                {
                                    _lapValid = false;
                                    _lapStartT = null;
                                    _prevDist = currDistM.Value;
                                    _prevTimeS = timeS;
                                    _prevSpeedMs = speedVal;
                                    _prevBinIdx = binIdx;
                                    _currLapDeltaS = null;
                                }
                            }
                            else
                            {
                                bool crossedSf = (currDistM.Value - _prevDist.Value) < -0.5 * lapLen;
                                if (crossedSf && stepM > 0.0)
                                {
                                    double sfOff = LiveFeedbackEngine.PosMod(lapLen - _prevDist.Value, lapLen);
                                    double alpha = sfOff / stepM;
                                    double tSf = _prevTimeS.Value + alpha * dt;
                                    double vSfKmh = (_prevSpeedMs.Value + alpha * (speedVal - _prevSpeedMs.Value)) * 3.6;

                                    if (_lapStartT.HasValue)
                                    {
                                        double endTime = tSf - _lapStartT.Value;
                                        if (_lapValid)
                                        {
                                            if (_prevBinIdx.HasValue)
                                                RecordBinRangeLocked(_prevBinIdx.Value, _numBins - 1, vSfKmh, endTime);
                                            PromoteCompletedLapLocked(endTime);
                                        }
                                        else if (endTime > 2.0)
                                        {
                                            _lastLapS = endTime;
                                        }
                                    }

                                    _currLapSpeed = CreateNullList(_numBins);
                                    _currLapElapsed = CreateNullList(_numBins);
                                    _pendingBins.Clear();
                                    _pendingLapReset = true;
                                    _lapValid = true;
                                    _lapStartT = tSf;
                                    _prevBinIdx = 0;
                                    RecordBinRangeLocked(0, 0, vSfKmh, 0.0);
                                }

                                double? elapsedNow = _lapStartT.HasValue ? (timeS - _lapStartT.Value) : (double?)null;
                                _currLapTimeS = elapsedNow;
                                if (_lapValid)
                                {
                                    int startB = (_prevBinIdx.HasValue && binIdx >= _prevBinIdx.Value)
                                        ? _prevBinIdx.Value
                                        : binIdx;
                                    RecordBinRangeLocked(startB, binIdx, speedKmh, elapsedNow);
                                }

                                double? refT = InterpBestLapTimeLocked(currDistM.Value, lapLen);
                                _currLapDeltaS = (elapsedNow.HasValue && refT.HasValue) ? (elapsedNow.Value - refT.Value) : (double?)null;

                                _prevDist = currDistM.Value;
                                _prevTimeS = timeS;
                                _prevSpeedMs = speedVal;
                                _prevBinIdx = binIdx;
                            }
                        }
                    }
                }

                if (exitEvents != null)
                {
                    foreach (var ev in exitEvents)
                    {
                        double exitKmh = ev.ExitSpeedMs * 3.6;
                        double? exitDiff = ev.RefExitSpeedMs.HasValue
                            ? (ev.ExitSpeedMs - ev.RefExitSpeedMs.Value) * 3.6
                            : (double?)null;

                        _segment = new SegmentInfo
                        {
                            TurnIndex = ev.TurnIndex,
                            TurnName = ev.TurnName,
                            Phase = "exit",
                            BestS = ev.RefTotalTimeS.HasValue ? Math.Round(ev.RefTotalTimeS.Value, 3) : (double?)null,
                            DeltaS = ev.PredTotalDeltaS.HasValue ? Math.Round(ev.PredTotalDeltaS.Value, 3) : (double?)null,
                            DeltaKind = "pred",
                            ExitKmh = Math.Round(exitKmh, 1),
                            ExitDiffKmh = exitDiff.HasValue ? Math.Round(exitDiff.Value, 1) : (double?)null,
                        };

                        string k = ev.TurnIndex.ToString();
                        if (ev.PredTotalDeltaS.HasValue)
                            _turnDeltas[k] = Math.Round(ev.PredTotalDeltaS.Value, 4);

                        _turnTimes.TryGetValue(k, out var prevT);
                        double? bestS = ev.RefTotalTimeS.HasValue
                            ? Math.Round(ev.RefTotalTimeS.Value, 3)
                            : prevT?.BestS;
                        double? predDelta = ev.PredTotalDeltaS.HasValue
                            ? Math.Round(ev.PredTotalDeltaS.Value, 3)
                            : (double?)null;
                        double? predTotal = (ev.RefTotalTimeS.HasValue && ev.PredTotalDeltaS.HasValue)
                            ? Math.Round(ev.RefTotalTimeS.Value + ev.PredTotalDeltaS.Value, 3)
                            : prevT?.LastS;

                        _turnTimes[k] = new TurnTimeEntry
                        {
                            LastS = predTotal,
                            BestS = bestS,
                            DeltaS = predDelta,
                            Kind = "pred",
                        };
                    }
                }

                bool bestTurnsUpdated = false;
                if (completeEvents != null)
                {
                    foreach (var cev in completeEvents)
                    {
                        string k = cev.TurnIndex.ToString();
                        _turnBests[k] = Math.Round(cev.BestTotalTimeS, 4);
                        _turnTimes[k] = new TurnTimeEntry
                        {
                            LastS = Math.Round(cev.TotalTimeS, 3),
                            BestS = Math.Round(cev.BestTotalTimeS, 3),
                            DeltaS = cev.ActualTotalDeltaS.HasValue ? Math.Round(cev.ActualTotalDeltaS.Value, 3) : (double?)null,
                            Kind = "actual",
                        };
                        if (cev.ActualTotalDeltaS.HasValue)
                        {
                            _turnDeltas[k] = Math.Round(cev.ActualTotalDeltaS.Value, 4);
                            if (_segment != null && _segment.TurnIndex == cev.TurnIndex)
                            {
                                _segment.DeltaS = Math.Round(cev.ActualTotalDeltaS.Value, 3);
                                _segment.DeltaKind = "actual";
                                _segment.BestS = Math.Round(cev.BestTotalTimeS, 3);
                            }
                        }
                        if (cev.BenchmarkUpdated)
                            bestTurnsUpdated = true;
                    }
                }

                if (bestTurnsUpdated && track != null && benchmarkStore != null)
                {
                    _bestTurnsSpeed = BuildBestTurnsSpeedGrid(track, _gridDistsM, benchmarkStore.AllBenchmarks());
                    BroadcastLocked(SerializeBestTurnsLocked());
                }

                if (isLive && (_pendingLapReset || (nowMono - _lastTickMono) >= TickMinIntervalS))
                {
                    BroadcastLocked(SerializeTickLocked(nowMono));
                }
            }
        }

        private string SerializeInitLocked()
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteString("type", "init");
                w.WritePropertyName("track");
                WriteTrackInfo(w, _track, _numBins);

                w.WritePropertyName("best_lap_speed");
                if (_bestLap != null)
                {
                    w.WriteStartArray();
                    foreach (double v in _bestLap.SpeedKmh)
                        WriteFiniteNumber(w, Math.Round(v, 2));
                    w.WriteEndArray();
                }
                else
                {
                    w.WriteNullValue();
                }

                w.WritePropertyName("best_turns_speed");
                if (_bestTurnsSpeed != null)
                    WriteNullableDoubleArray(w, _bestTurnsSpeed);
                else
                    w.WriteNullValue();

                w.WritePropertyName("curr_lap_speed");
                WriteNullableDoubleArray(w, _currLapSpeed);

                w.WritePropertyName("turn_deltas");
                WriteDoubleDict(w, _turnDeltas);

                w.WritePropertyName("turn_bests");
                WriteDoubleDict(w, _turnBests);

                w.WritePropertyName("turn_times");
                WriteTurnTimesDict(w, _turnTimes);

                WriteNullableDoubleProp(w, "best_lap_s", _bestLap != null ? Math.Round(_bestLap.LapTimeS, 4) : (double?)null);
                WriteNullableDoubleProp(w, "last_lap_s", _lastLapS.HasValue ? Math.Round(_lastLapS.Value, 4) : (double?)null);

                w.WritePropertyName("segment");
                WriteSegment(w, _segment);

                w.WriteEndObject();
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        private string SerializeTrackMessageLocked()
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteString("type", "track");
                w.WritePropertyName("track");
                WriteTrackInfo(w, _track, _numBins);
                w.WriteEndObject();
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        private string SerializeBestLapLocked(double lapTimeS, double[] speedArr)
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteString("type", "best_lap");
                w.WriteNumber("best_lap_s", Math.Round(lapTimeS, 3));
                w.WriteStartArray("speeds");
                foreach (double v in speedArr)
                    WriteFiniteNumber(w, Math.Round(v, 2));
                w.WriteEndArray();
                w.WriteEndObject();
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        private string SerializeBestTurnsLocked()
        {
            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteString("type", "best_turns");
                w.WritePropertyName("speeds");
                WriteNullableDoubleArray(w, _bestTurnsSpeed);
                w.WritePropertyName("turn_bests");
                WriteDoubleDict(w, _turnBests);
                w.WritePropertyName("turn_times");
                WriteTurnTimesDict(w, _turnTimes);
                w.WriteEndObject();
            }
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        private string SerializeTickLocked(double nowMono)
        {
            bool gazeFresh = _gazeValid && _gazeX.HasValue && _gazeY.HasValue &&
                             (nowMono - _gazeMono) <= GazeStaleTimeoutS;

            var turnDeltas = new Dictionary<string, double>(_turnDeltas);
            var turnTimes = new Dictionary<string, TurnTimeEntry>(_turnTimes.Count);
            foreach (var kvp in _turnTimes)
                turnTimes[kvp.Key] = kvp.Value.Clone();

            foreach (var kvp in _liveTurnDeltas)
            {
                turnDeltas[kvp.Key] = kvp.Value;
                if (turnTimes.TryGetValue(kvp.Key, out var entry))
                {
                    entry.DeltaS = Math.Round(kvp.Value, 3);
                    entry.Live = true;
                }
                else
                {
                    turnTimes[kvp.Key] = new TurnTimeEntry
                    {
                        LastS = null,
                        BestS = _turnBests.TryGetValue(kvp.Key, out double bs) ? Math.Round(bs, 3) : (double?)null,
                        DeltaS = Math.Round(kvp.Value, 3),
                        Kind = "live",
                        Live = true,
                    };
                }
            }

            using var ms = new MemoryStream();
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteString("type", "tick");
                w.WriteBoolean("lap_reset", _pendingLapReset);

                w.WriteStartArray("lap_pts");
                for (int i = 0; i < _pendingBins.Count; i++)
                {
                    w.WriteStartArray();
                    w.WriteNumberValue(_pendingBins[i].BinIdx);
                    WriteFiniteNumber(w, _pendingBins[i].Speed);
                    w.WriteEndArray();
                }
                w.WriteEndArray();

                w.WriteNumber("lap_num", _lapNum);
                WriteNullableDoubleProp(w, "lap_time_s", _currLapTimeS.HasValue ? Math.Round(_currLapTimeS.Value, 3) : (double?)null);
                WriteNullableDoubleProp(w, "lap_delta_s", _currLapDeltaS.HasValue ? Math.Round(_currLapDeltaS.Value, 3) : (double?)null);
                WriteNullableDoubleProp(w, "best_lap_s", _bestLap != null ? Math.Round(_bestLap.LapTimeS, 3) : (double?)null);
                WriteNullableDoubleProp(w, "last_lap_s", _lastLapS.HasValue ? Math.Round(_lastLapS.Value, 3) : (double?)null);
                WriteNullableDoubleProp(w, "dist_m", _currDistM.HasValue ? Math.Round(_currDistM.Value, 2) : (double?)null);

                w.WritePropertyName("speed_kmh");
                WriteFiniteNumber(w, Math.Round(_currSpeedKmh, 2));
                w.WritePropertyName("throttle");
                WriteFiniteNumber(w, Math.Round(_throttlePct, 1));
                w.WritePropertyName("brake");
                WriteFiniteNumber(w, Math.Round(_brakePct, 1));
                w.WritePropertyName("clutch");
                WriteFiniteNumber(w, Math.Round(_clutchPct, 1));
                WriteNullableDoubleProp(w, "steering_deg", _steeringDeg.HasValue ? Math.Round(_steeringDeg.Value, 2) : (double?)null);

                w.WritePropertyName("slide_pct");
                if (_slidePct[0].HasValue || _slidePct[1].HasValue || _slidePct[2].HasValue || _slidePct[3].HasValue)
                {
                    w.WriteStartArray();
                    for (int i = 0; i < 4; i++)
                    {
                        if (_slidePct[i].HasValue && double.IsFinite(_slidePct[i].Value))
                            WriteFiniteNumber(w, Math.Round(_slidePct[i].Value, 1));
                        else
                            w.WriteNullValue();
                    }
                    w.WriteEndArray();
                }
                else
                {
                    w.WriteNullValue();
                }

                w.WritePropertyName("segment");
                WriteSegment(w, _segment);

                w.WritePropertyName("turn_deltas");
                WriteDoubleDict(w, turnDeltas);

                w.WritePropertyName("turn_times");
                WriteTurnTimesDict(w, turnTimes);

                w.WriteStartObject("gaze");
                w.WriteBoolean("valid", gazeFresh);
                if (gazeFresh)
                {
                    w.WritePropertyName("x");
                    WriteFiniteNumber(w, Math.Round(_gazeX.Value, 4));
                    w.WritePropertyName("y");
                    WriteFiniteNumber(w, Math.Round(_gazeY.Value, 4));
                }
                w.WriteEndObject();

                w.WriteEndObject();
            }

            _pendingBins.Clear();
            _pendingLapReset = false;
            _lastTickMono = nowMono;
            return Encoding.UTF8.GetString(ms.ToArray());
        }

        private static void WriteFiniteNumber(Utf8JsonWriter w, double val)
        {
            w.WriteNumberValue(double.IsFinite(val) ? val : 0.0);
        }

        private static void WriteNullableDoubleProp(Utf8JsonWriter w, string name, double? val)
        {
            w.WritePropertyName(name);
            if (val.HasValue && double.IsFinite(val.Value))
                w.WriteNumberValue(val.Value);
            else
                w.WriteNullValue();
        }

        private static void WriteNullableDoubleArray(Utf8JsonWriter w, IReadOnlyList<double?> arr)
        {
            w.WriteStartArray();
            if (arr != null)
            {
                for (int i = 0; i < arr.Count; i++)
                {
                    if (arr[i].HasValue && double.IsFinite(arr[i].Value))
                        w.WriteNumberValue(arr[i].Value);
                    else
                        w.WriteNullValue();
                }
            }
            w.WriteEndArray();
        }

        private static void WriteDoubleDict(Utf8JsonWriter w, IReadOnlyDictionary<string, double> dict)
        {
            w.WriteStartObject();
            foreach (var kvp in dict)
            {
                if (double.IsFinite(kvp.Value))
                    w.WriteNumber(kvp.Key, kvp.Value);
            }
            w.WriteEndObject();
        }

        private static void WriteTurnTimesDict(Utf8JsonWriter w, IReadOnlyDictionary<string, TurnTimeEntry> dict)
        {
            w.WriteStartObject();
            foreach (var kvp in dict)
            {
                var t = kvp.Value;
                w.WriteStartObject(kvp.Key);
                WriteNullableDoubleProp(w, "last_s", t.LastS);
                WriteNullableDoubleProp(w, "best_s", t.BestS);
                WriteNullableDoubleProp(w, "delta_s", t.DeltaS);
                if (t.Kind != null) w.WriteString("kind", t.Kind); else w.WriteNull("kind");
                if (t.Live.HasValue) w.WriteBoolean("live", t.Live.Value);
                w.WriteEndObject();
            }
            w.WriteEndObject();
        }

        private static void WriteSegment(Utf8JsonWriter w, SegmentInfo seg)
        {
            if (seg == null)
            {
                w.WriteNullValue();
                return;
            }
            w.WriteStartObject();
            w.WriteNumber("turn_index", seg.TurnIndex);
            w.WriteString("turn_name", seg.TurnName ?? "");
            w.WriteString("phase", seg.Phase ?? "");
            WriteNullableDoubleProp(w, "best_s", seg.BestS);
            WriteNullableDoubleProp(w, "delta_s", seg.DeltaS);
            w.WriteString("delta_kind", seg.DeltaKind ?? "");
            w.WritePropertyName("exit_kmh");
            WriteFiniteNumber(w, seg.ExitKmh);
            WriteNullableDoubleProp(w, "exit_diff_kmh", seg.ExitDiffKmh);
            w.WriteEndObject();
        }

        private static void WriteTrackInfo(Utf8JsonWriter w, TrackData track, int numBins)
        {
            if (track == null)
            {
                w.WriteNullValue();
                return;
            }
            w.WriteStartObject();
            w.WriteString("track_name", track.TrackName ?? "");
            w.WriteNumber("lap_length", Math.Round(track.LapLength, 3));
            w.WriteNumber("num_bins", numBins);
            w.WriteStartArray("turns");
            foreach (var t in track.Turns)
            {
                w.WriteStartObject();
                w.WriteNumber("index", t.Index);
                w.WriteString("name", t.Name ?? "");
                w.WriteNumber("corner_start", Math.Round(t.CornerStart, 2));
                w.WriteNumber("corner_end", Math.Round(t.CornerEnd, 2));
                w.WriteNumber("straight_end", Math.Round(t.StraightEnd, 2));
                w.WriteNumber("corner_length", Math.Round(t.CornerLength, 2));
                w.WriteNumber("straight_length", Math.Round(t.StraightLength, 2));
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
    }
}
