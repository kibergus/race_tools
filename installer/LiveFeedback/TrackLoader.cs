using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Threading;

namespace BrBrDbTelemetry.LiveFeedback
{
    public readonly struct TrackCorrection
    {
        public static readonly TrackCorrection Zero = new TrackCorrection(0.0, 0.0, 0.0);

        public double NorthM { get; }
        public double EastM { get; }
        public double AngleDeg { get; }

        public TrackCorrection(double northM, double eastM, double angleDeg)
        {
            NorthM = northM;
            EastM = eastM;
            AngleDeg = angleDeg;
        }
    }

    public sealed class TrackOrigin
    {
        public double Lat { get; }
        public double Lon { get; }
        public double Heading { get; }
        public int ZNorthSign { get; }
        public TrackCorrection Correction { get; }

        public TrackOrigin(
            double lat,
            double lon,
            double heading = 0.0,
            int zNorthSign = 1,
            TrackCorrection? correction = null)
        {
            Lat = lat;
            Lon = lon;
            Heading = heading;
            ZNorthSign = zNorthSign >= 0 ? 1 : -1;
            Correction = correction ?? TrackCorrection.Zero;
        }

        public static (double MetersPerDegLat, double MetersPerDegLon) Wgs84MetersPerDegree(double latDeg)
        {
            double phi = latDeg * (Math.PI / 180.0);
            double mLat = 111132.92 - 559.82 * Math.Cos(2.0 * phi) + 1.175 * Math.Cos(4.0 * phi);
            double mLon = 111412.84 * Math.Cos(phi) - 93.5 * Math.Cos(3.0 * phi) + 0.118 * Math.Cos(5.0 * phi);
            return (mLat, mLon);
        }

        public (double Lat, double Lon) ToGps(double x, double z)
        {
            double east = x;
            double north = z * ZNorthSign;

            double angleDeg = Correction.AngleDeg - Heading;
            if (angleDeg != 0.0)
            {
                double angleRad = angleDeg * (Math.PI / 180.0);
                double cosA = Math.Cos(angleRad);
                double sinA = Math.Sin(angleRad);
                double eastRot = east * cosA - north * sinA;
                double northRot = east * sinA + north * cosA;
                east = eastRot;
                north = northRot;
            }

            east += Correction.EastM;
            north += Correction.NorthM;

            var (mLat, mLon) = Wgs84MetersPerDegree(Lat);
            double lat = Lat + (north / mLat);
            double lon = Lon + (east / mLon);
            return (lat, lon);
        }
    }

    public sealed class TurnDef
    {
        public int Index { get; }
        public string Name { get; }
        public double CornerStart { get; }
        public double CornerEnd { get; }
        public double StraightEnd { get; }
        public double CornerLength { get; }
        public double StraightLength { get; }
        public double[] Apexes { get; }

        public TurnDef(
            int index,
            string name,
            double cornerStart,
            double cornerEnd,
            double straightEnd,
            double cornerLength,
            double straightLength,
            double[] apexes)
        {
            Index = index;
            Name = name;
            CornerStart = cornerStart;
            CornerEnd = cornerEnd;
            StraightEnd = straightEnd;
            CornerLength = cornerLength;
            StraightLength = straightLength;
            Apexes = apexes ?? Array.Empty<double>();
        }
    }

    public sealed class TrackData
    {
        public string TrackName { get; }
        public double LapLength { get; }
        public double[] ClLat { get; }
        public double[] ClLon { get; }
        public double[] ClDist { get; }
        public double CosLatTrack { get; }
        public double? RefLat { get; }
        public double? RefLon { get; }
        public double MaxDistM { get; }
        public TrackOrigin Origin { get; }
        public IReadOnlyList<TurnDef> Turns { get; }

        public TrackData(
            string trackName,
            double lapLength,
            double[] clLat,
            double[] clLon,
            double[] clDist,
            double cosLatTrack,
            double? refLat,
            double? refLon,
            double maxDistM,
            TrackOrigin origin,
            IReadOnlyList<TurnDef> turns)
        {
            TrackName = trackName;
            LapLength = lapLength;
            ClLat = clLat;
            ClLon = clLon;
            ClDist = clDist;
            CosLatTrack = cosLatTrack;
            RefLat = refLat;
            RefLon = refLon;
            MaxDistM = maxDistM;
            Origin = origin;
            Turns = turns;
        }
    }

    public sealed class TrackLoader
    {
        public const string DefaultUserAgent = "BrBrDbTelemetry/1.0";
        private static readonly HttpClient SharedHttp = new HttpClient();

        private readonly object _lock = new object();
        private readonly Dictionary<(string BaseUrl, string TrackLower, string LeagueLower), TrackData> _cache
            = new Dictionary<(string, string, string), TrackData>();

        public void ClearCache()
        {
            lock (_lock)
            {
                _cache.Clear();
            }
        }

        private TrackData CacheTrack(string baseUrl, string normName, string normLeague, TrackData parsed)
        {
            var key = (baseUrl, normName, normLeague);
            var canonicalKey = (baseUrl, (parsed.TrackName ?? "").Trim().ToLowerInvariant(), normLeague);
            lock (_lock)
            {
                _cache[key] = parsed;
                _cache[canonicalKey] = parsed;
            }
            return parsed;
        }

        public TrackData Fetch(
            string serverUrl,
            string trackName,
            string league = "",
            string apiKey = "",
            TimeSpan? timeout = null)
        {
            string baseUrl = (serverUrl ?? "").Trim().TrimEnd('/');
            string normName = (trackName ?? "").Trim().ToLowerInvariant();
            string normLeague = (league ?? "").Trim().ToLowerInvariant();
            var cacheKey = (baseUrl, normName, normLeague);

            lock (_lock)
            {
                if (_cache.TryGetValue(cacheKey, out var cached))
                    return cached;
            }

            string url = $"{baseUrl}/api/track_data?track={Uri.EscapeDataString((trackName ?? "").Trim())}";
            if (!string.IsNullOrWhiteSpace(league))
                url += $"&league={Uri.EscapeDataString(league.Trim())}";

            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("Accept", "application/json");
            req.Headers.TryAddWithoutValidation("User-Agent", DefaultUserAgent);
            if (!string.IsNullOrWhiteSpace(apiKey))
                req.Headers.TryAddWithoutValidation("X-API-Key", apiKey.Trim());

            using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(5));
            using var resp = SharedHttp.SendAsync(req, cts.Token).GetAwaiter().GetResult();
            string body = resp.Content.ReadAsStringAsync(cts.Token).GetAwaiter().GetResult();
            if (!resp.IsSuccessStatusCode)
            {
                string detail = ExtractErrorDetail(body);
                string msg = $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase} fetching track '{trackName}'";
                if (!string.IsNullOrEmpty(detail))
                    msg += $": {detail}";
                throw new InvalidOperationException(msg);
            }

            var parsed = ParseTrackPayload(body, fallbackName: trackName, league: league);
            return CacheTrack(baseUrl, normName, normLeague, parsed);
        }

        public static TrackData ParseTrackPayload(string json, string fallbackName = "", string league = "")
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("Track payload must be a JSON object.");

            var root = doc.RootElement;
            string trackName = GetString(root, "track_name");
            if (string.IsNullOrWhiteSpace(trackName))
                trackName = string.IsNullOrWhiteSpace(fallbackName) ? "Unknown Track" : fallbackName;

            var clLatList = new List<double>();
            var clLonList = new List<double>();
            var clDistList = new List<double>();

            if (TryGetArray(root, "center_line", out var clArr) || TryGetArray(root, "centerline", out clArr))
            {
                foreach (var pt in clArr.EnumerateArray())
                {
                    if (pt.ValueKind != JsonValueKind.Object)
                        continue;
                    if (TryGetDouble(pt, "lat", out double lat) &&
                        TryGetDouble(pt, "lon", out double lon) &&
                        TryGetDouble(pt, "dist", out double dist))
                    {
                        clLatList.Add(lat);
                        clLonList.Add(lon);
                        clDistList.Add(dist);
                    }
                }
            }

            double[] clLat = clLatList.ToArray();
            double[] clLon = clLonList.ToArray();
            double[] clDist = clDistList.ToArray();

            double lapLength = TryGetDouble(root, "lap_length", out double rawLapLen) ? rawLapLen : 0.0;
            if (lapLength <= 0.0 && clDist.Length > 0)
            {
                double maxDist = double.NegativeInfinity;
                for (int i = 0; i < clDist.Length; i++)
                {
                    if (clDist[i] > maxDist)
                        maxDist = clDist[i];
                }
                lapLength = maxDist;
            }
            if (lapLength <= 0.0)
                lapLength = 1000.0;

            TrackCorrection topCorrection = ParseCorrection(root, out bool hasTopCorrection);
            TrackOrigin origin = null;
            if (root.TryGetProperty("origin", out var originEl) && originEl.ValueKind == JsonValueKind.Object)
            {
                if (TryGetDouble(originEl, "lat", out double oLat) &&
                    TryGetDouble(originEl, "lon", out double oLon))
                {
                    double heading = TryGetDouble(originEl, "heading", out double h) ? h : 0.0;
                    TrackCorrection corr = ParseCorrection(originEl, out bool hasInnerCorr);
                    if (!hasInnerCorr && hasTopCorrection)
                        corr = topCorrection;

                    int zSign;
                    if (TryGetDouble(originEl, "z_north_sign", out double zRaw) && zRaw != 0.0)
                    {
                        zSign = zRaw >= 0.0 ? 1 : -1;
                    }
                    else
                    {
                        string sim = (GetString(originEl, "simulator") ?? "").Trim().ToLowerInvariant();
                        bool isAc = sim.Contains("assetto") || IsAcFamilyLeague(league);
                        zSign = isAc ? -1 : 1;
                    }

                    origin = new TrackOrigin(oLat, oLon, heading, zSign, corr);
                }
            }

            double? refLat = null;
            double? refLon = null;
            double cosLatTrack = 1.0;
            double maxDistM = 0.0;
            if (clLat.Length > 0)
            {
                double sumLat = 0.0;
                double sumLon = 0.0;
                for (int i = 0; i < clLat.Length; i++)
                {
                    sumLat += clLat[i];
                    sumLon += clLon[i];
                }
                refLat = sumLat / clLat.Length;
                refLon = sumLon / clLon.Length;
                cosLatTrack = Math.Cos(refLat.Value * (Math.PI / 180.0));
                maxDistM = 5000.0;
            }
            else if (origin != null)
            {
                refLat = origin.Lat;
                refLon = origin.Lon;
                cosLatTrack = Math.Cos(refLat.Value * (Math.PI / 180.0));
                maxDistM = 5000.0;
            }

            var turnElements = new List<JsonElement>();
            if (TryGetArray(root, "turns", out var turnsArr))
            {
                foreach (var t in turnsArr.EnumerateArray())
                {
                    if (t.ValueKind == JsonValueKind.Object)
                        turnElements.Add(t);
                }
            }

            var turns = new List<TurnDef>(turnElements.Count);
            int numTurns = turnElements.Count;
            for (int i = 0; i < numTurns; i++)
            {
                var t = turnElements[i];
                var prevT = turnElements[(i - 1 + numTurns) % numTurns];
                var nextT = turnElements[(i + 1) % numTurns];

                double rawStart = TryGetDouble(t, "start", out double sVal)
                    ? sVal
                    : (TryGetDouble(prevT, "end", out double peVal) ? peVal : 0.0);
                double rawEnd = TryGetDouble(t, "end", out double eVal) ? eVal : rawStart;
                double rawNextStart = TryGetDouble(nextT, "start", out double nsVal) ? nsVal : rawEnd;

                double cornerStart = LiveFeedbackEngine.PosMod(rawStart, lapLength);
                double cornerEnd = LiveFeedbackEngine.PosMod(rawEnd, lapLength);
                double nextStart = LiveFeedbackEngine.PosMod(rawNextStart, lapLength);

                double cornerLength = LiveFeedbackEngine.PosMod(cornerEnd - cornerStart, lapLength);
                double rawStraight = LiveFeedbackEngine.PosMod(nextStart - cornerEnd, lapLength);

                bool isOverlap =
                    (i < numTurns - 1 && nextStart <= cornerEnd && cornerEnd >= cornerStart) ||
                    (numTurns >= 3 && rawStraight > 0.65 * lapLength);

                double straightLength = isOverlap ? 0.0 : rawStraight;
                double straightEnd = isOverlap ? cornerEnd : nextStart;

                string turnName = GetString(t, "name");
                if (string.IsNullOrWhiteSpace(turnName))
                    turnName = $"Turn {i + 1}";

                turns.Add(new TurnDef(
                    index: i,
                    name: turnName,
                    cornerStart: cornerStart,
                    cornerEnd: cornerEnd,
                    straightEnd: straightEnd,
                    cornerLength: cornerLength,
                    straightLength: straightLength,
                    apexes: ParseApexes(t)));
            }

            return new TrackData(
                trackName: trackName,
                lapLength: lapLength,
                clLat: clLat,
                clLon: clLon,
                clDist: clDist,
                cosLatTrack: cosLatTrack,
                refLat: refLat,
                refLon: refLon,
                maxDistM: maxDistM,
                origin: origin,
                turns: turns);
        }

        public static TrackOrigin ResolveTrackOrigin(
            TrackData track,
            string league,
            IReadOnlyDictionary<string, string> metadata)
        {
            bool isAcFamily = IsAcFamilyLeague(league);
            TrackOrigin serverOrigin = track?.Origin;
            int zSign = serverOrigin?.ZNorthSign ?? (isAcFamily ? -1 : 1);
            TrackCorrection corr = serverOrigin?.Correction ?? TrackCorrection.Zero;

            double? metaLat = ParseFloatMeta(metadata, "track origin latitude", "track_origin_lat");
            double? metaLon = ParseFloatMeta(metadata, "track origin longitude", "track_origin_lon");
            double? metaHeading = ParseFloatMeta(metadata, "track origin heading", "track_origin_heading");

            if (metaLat.HasValue && metaLon.HasValue)
            {
                double heading = metaHeading ?? serverOrigin?.Heading ?? 0.0;
                return new TrackOrigin(metaLat.Value, metaLon.Value, heading, zSign, corr);
            }

            return serverOrigin;
        }

        private static bool IsAcFamilyLeague(string league)
        {
            string norm = (league ?? "").Trim().ToLowerInvariant();
            return norm == "acevo" || norm == "ac" || norm == "acr";
        }

        private static double? ParseFloatMeta(IReadOnlyDictionary<string, string> metadata, params string[] keys)
        {
            if (metadata == null)
                return null;

            foreach (string target in keys)
            {
                foreach (var kvp in metadata)
                {
                    if (!string.Equals((kvp.Key ?? "").Trim(), target, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (string.IsNullOrWhiteSpace(kvp.Value))
                        continue;
                    if (double.TryParse(kvp.Value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double val) &&
                        double.IsFinite(val))
                    {
                        return val;
                    }
                }
            }
            return null;
        }

        private static TrackCorrection ParseCorrection(JsonElement obj, out bool found)
        {
            found = false;
            if (!obj.TryGetProperty("correction", out var corrEl) || corrEl.ValueKind != JsonValueKind.Object)
                return TrackCorrection.Zero;

            found = true;
            double northM = TryGetDouble(corrEl, "north_m", out double n) ? n : 0.0;
            double eastM = TryGetDouble(corrEl, "east_m", out double e) ? e : 0.0;
            double angleDeg = TryGetDouble(corrEl, "angle_deg", out double a) ? a : 0.0;
            return new TrackCorrection(northM, eastM, angleDeg);
        }

        private static double[] ParseApexes(JsonElement rawTurn)
        {
            JsonElement apexEl;
            if (!rawTurn.TryGetProperty("apexes_m", out apexEl) && !rawTurn.TryGetProperty("apex", out apexEl))
                return Array.Empty<double>();

            if (apexEl.ValueKind == JsonValueKind.Number && apexEl.TryGetDouble(out double single))
                return new[] { single };

            if (apexEl.ValueKind == JsonValueKind.Array)
            {
                var list = new List<double>();
                foreach (var item in apexEl.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Number && item.TryGetDouble(out double v))
                        list.Add(v);
                }
                return list.ToArray();
            }

            return Array.Empty<double>();
        }

        private static string ExtractErrorDetail(string rawErr)
        {
            if (string.IsNullOrWhiteSpace(rawErr))
                return "";
            string trimmed = rawErr.Length > 512 ? rawErr.Substring(0, 512).Trim() : rawErr.Trim();
            try
            {
                using var doc = JsonDocument.Parse(trimmed);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    string err = GetString(doc.RootElement, "error") ?? GetString(doc.RootElement, "title");
                    if (!string.IsNullOrWhiteSpace(err))
                        return err.Trim();
                }
            }
            catch
            {
            }
            return trimmed;
        }

        private static string GetString(JsonElement obj, string propName)
        {
            if (obj.TryGetProperty(propName, out var el) && el.ValueKind == JsonValueKind.String)
                return el.GetString();
            return null;
        }

        private static bool TryGetArray(JsonElement obj, string propName, out JsonElement arr)
        {
            if (obj.TryGetProperty(propName, out arr) && arr.ValueKind == JsonValueKind.Array)
                return true;
            arr = default;
            return false;
        }

        private static bool TryGetDouble(JsonElement obj, string propName, out double val)
        {
            if (obj.TryGetProperty(propName, out var el) &&
                el.ValueKind == JsonValueKind.Number &&
                el.TryGetDouble(out val) &&
                double.IsFinite(val))
            {
                return true;
            }
            val = 0.0;
            return false;
        }
    }
}
