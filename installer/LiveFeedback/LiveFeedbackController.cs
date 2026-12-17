using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace BrBrDbTelemetry.LiveFeedback
{
    public sealed class TurnUiRow
    {
        public int TurnIndex { get; init; }
        public string TurnName { get; init; }
        public double? BestTotalTimeS { get; set; }
        public double? LastCornerDeltaS { get; set; }
        public double? LastExitSpeedKmh { get; set; }
        public double? RefExitSpeedKmh { get; set; }
        public double? PredStraightDeltaS { get; set; }
        public double? PredTotalDeltaS { get; set; }
        public double? ActualTotalDeltaS { get; set; }

        public TurnUiRow Clone() => new TurnUiRow
        {
            TurnIndex = TurnIndex,
            TurnName = TurnName,
            BestTotalTimeS = BestTotalTimeS,
            LastCornerDeltaS = LastCornerDeltaS,
            LastExitSpeedKmh = LastExitSpeedKmh,
            RefExitSpeedKmh = RefExitSpeedKmh,
            PredStraightDeltaS = PredStraightDeltaS,
            PredTotalDeltaS = PredTotalDeltaS,
            ActualTotalDeltaS = ActualTotalDeltaS,
        };
    }

    public sealed class UiSnapshot
    {
        public bool SessionActive { get; init; }
        public string DriverName { get; init; } = "";
        public string TrackName { get; init; } = "";
        public string League { get; init; } = "";
        public string ClassName { get; init; } = "";
        public int LapNum { get; init; }
        public int SamplesReceived { get; init; }
        public int ReconnectCount { get; init; }
        public string TrackStatus { get; init; } = "";
        public bool TrackError { get; init; }
        public TurnExitEvent LastExitEvent { get; init; }
        public List<TurnUiRow> TurnRows { get; init; } = new List<TurnUiRow>();
        public double LastPacketMono { get; init; }
        public int GazeSamplesReceived { get; init; }
        public int GazeValidReceived { get; init; }
        public double LastGazeMono { get; init; }
        public bool LastGazeValid { get; init; }
    }

    public sealed class LiveFeedbackController
    {
        public const string DefaultServerUrl = "https://brbrdb.brbrkitten.com";

        private readonly object _lock = new object();
        private string _activeSessionKey;
        private Dictionary<string, string> _activeMetadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private LiveFeedbackEngine _engine;
        private string _trackStatus = "Waiting for telemetry stream...";
        private bool _trackError;
        private int _samplesReceived;
        private int _gazeSamplesReceived;
        private int _gazeValidReceived;
        private int _reconnectCount;
        private TurnExitEvent _lastExitEvent;
        private Dictionary<int, TurnUiRow> _turnRows = new Dictionary<int, TurnUiRow>();
        private double _lastCueMono;
        private double _lastPacketMono;
        private double _lastGazeMono;
        private bool _lastGazeValid;

        public string ServerUrl { get; private set; }
        public string ApiKey { get; private set; }
        public TrackLoader TrackLoader { get; }
        public AudioCuePlayer Audio { get; }
        public double MinCueIntervalS { get; }
        public OverlayStateHub OverlayHub { get; }

        public LiveFeedbackController(
            string serverUrl = DefaultServerUrl,
            string apiKey = "",
            TrackLoader trackLoader = null,
            AudioCuePlayer audio = null,
            double minCueIntervalS = 0.4,
            OverlayStateHub overlayHub = null)
        {
            ServerUrl = string.IsNullOrWhiteSpace(serverUrl) ? DefaultServerUrl : serverUrl.Trim();
            ApiKey = (apiKey ?? "").Trim();
            TrackLoader = trackLoader ?? new TrackLoader();
            Audio = audio ?? new AudioCuePlayer();
            MinCueIntervalS = minCueIntervalS;
            OverlayHub = overlayHub ?? new OverlayStateHub();
        }

        public static double NowMonotonic() =>
            (double)Stopwatch.GetTimestamp() / Stopwatch.Frequency;

        public void SetServerConfig(string serverUrl, string apiKey)
        {
            string cleanedUrl = string.IsNullOrWhiteSpace(serverUrl) ? DefaultServerUrl : serverUrl.Trim();
            string cleanedKey = (apiKey ?? "").Trim();
            lock (_lock)
            {
                if (!string.Equals(cleanedUrl, ServerUrl, StringComparison.Ordinal))
                {
                    ServerUrl = cleanedUrl;
                    TrackLoader.ClearCache();
                }
                ApiKey = cleanedKey;
            }
        }

        public void ResetBenchmarks()
        {
            lock (_lock)
            {
                if (_engine != null)
                {
                    _engine.ResetSession();
                    _turnRows = new Dictionary<int, TurnUiRow>();
                    foreach (var t in _engine.Track.Turns)
                        _turnRows[t.Index] = new TurnUiRow { TurnIndex = t.Index, TurnName = t.Name };
                }
                else
                {
                    _turnRows.Clear();
                }
                _lastExitEvent = null;
                OverlayHub.ResetBenchmarks();
            }
        }

        public void OnHeader(
            string sessionKey,
            Dictionary<string, string> metadata,
            List<Brt1Channel> channels,
            string streamApiKey)
        {
            string effServer;
            string effKey;
            lock (_lock)
            {
                bool sameSession = string.Equals(_activeSessionKey, sessionKey, StringComparison.Ordinal);
                _lastPacketMono = NowMonotonic();
                if (sameSession && _engine != null)
                {
                    _reconnectCount++;
                    return;
                }
                effServer = ServerUrl;
                effKey = !string.IsNullOrWhiteSpace(streamApiKey) ? streamApiKey.Trim() : ApiKey;
            }

            var metaLower = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (metadata != null)
            {
                foreach (var kvp in metadata)
                    metaLower[(kvp.Key ?? "").Trim()] = kvp.Value ?? "";
            }

            string rawTrack = metaLower.TryGetValue("track name", out string rt) ? (rt ?? "").Trim() : "";
            string league = metaLower.TryGetValue("league", out string lg) ? (lg ?? "").Trim() : "";

            LiveFeedbackEngine engine = null;
            var rows = new Dictionary<int, TurnUiRow>();
            string trackStatus;
            bool trackError = false;

            if (string.IsNullOrEmpty(rawTrack))
            {
                trackStatus = "Track name missing in stream metadata.";
                trackError = true;
            }
            else
            {
                try
                {
                    TrackData track = TrackLoader.Fetch(effServer, rawTrack, league: league, apiKey: effKey);
                    TrackOrigin origin = TrackLoader.ResolveTrackOrigin(track, league, metadata);

                    bool hasLatChannel = false;
                    if (channels != null)
                    {
                        foreach (var ch in channels)
                        {
                            if (string.Equals((ch.Name ?? "").Trim(), "latitude", StringComparison.OrdinalIgnoreCase))
                            {
                                hasLatChannel = true;
                                break;
                            }
                        }
                    }

                    if (origin == null && !hasLatChannel)
                        throw new InvalidOperationException($"No TrackOrigin returned for track '{rawTrack}' (league '{league}')");

                    engine = new LiveFeedbackEngine(
                        track: track,
                        origin: origin,
                        newBestThresholdS: Audio.NewBestThresholdS);

                    foreach (var t in track.Turns)
                        rows[t.Index] = new TurnUiRow { TurnIndex = t.Index, TurnName = t.Name };

                    trackStatus = $"Loaded {track.TrackName} ({track.Turns.Count} turns, {track.LapLength:F0} m)";
                }
                catch (Exception ex)
                {
                    trackStatus = $"Track load failed ({rawTrack}): {ex.Message}";
                    trackError = true;
                }
            }

            lock (_lock)
            {
                bool sameSession = string.Equals(_activeSessionKey, sessionKey, StringComparison.Ordinal);
                _activeSessionKey = sessionKey;
                _activeMetadata = metadata != null
                    ? new Dictionary<string, string>(metadata, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                _engine = engine;
                _turnRows = rows;
                _trackStatus = trackStatus;
                _trackError = trackError;
                _lastPacketMono = NowMonotonic();
                if (sameSession)
                {
                    _reconnectCount++;
                }
                else
                {
                    _samplesReceived = 0;
                    _reconnectCount = 0;
                    _lastExitEvent = null;
                }
                OverlayHub.SetTrack(engine?.Track);
            }
        }

        private void ApplyExitEventLocked(TurnExitEvent ev)
        {
            _lastExitEvent = ev;
            if (!_turnRows.TryGetValue(ev.TurnIndex, out var row))
            {
                row = new TurnUiRow { TurnIndex = ev.TurnIndex, TurnName = ev.TurnName };
                _turnRows[ev.TurnIndex] = row;
            }
            row.LastCornerDeltaS = ev.CornerDeltaS;
            row.LastExitSpeedKmh = ev.ExitSpeedMs * 3.6;
            row.RefExitSpeedKmh = ev.RefExitSpeedMs.HasValue ? ev.RefExitSpeedMs.Value * 3.6 : (double?)null;
            row.PredStraightDeltaS = ev.PredStraightDeltaS;
            row.PredTotalDeltaS = ev.PredTotalDeltaS;
            row.ActualTotalDeltaS = null;
        }

        private void ApplyCompleteEventLocked(TurnCompleteEvent cev)
        {
            if (!_turnRows.TryGetValue(cev.TurnIndex, out var row))
            {
                row = new TurnUiRow { TurnIndex = cev.TurnIndex, TurnName = cev.TurnName };
                _turnRows[cev.TurnIndex] = row;
            }
            row.BestTotalTimeS = cev.BestTotalTimeS;
            row.ActualTotalDeltaS = cev.ActualTotalDeltaS;
        }

        public void OnSamples(string sessionKey, List<DecodedSample> samples)
        {
            if (samples == null || samples.Count == 0)
                return;

            var cuesToPlay = new List<double>();
            bool batchIsBurst = samples.Count > 2;

            lock (_lock)
            {
                if (!string.Equals(sessionKey, _activeSessionKey, StringComparison.Ordinal))
                    return;

                double nowMono = NowMonotonic();
                _lastPacketMono = nowMono;
                _samplesReceived += samples.Count;
                var engine = _engine;
                if (engine == null)
                    return;

                foreach (var s in samples)
                {
                    bool effLive = s.IsLive && !batchIsBurst;
                    var (exitEvs, compEvs) = engine.ProcessSample(
                        timeS: s.TimeS,
                        x: s.X,
                        z: s.Z,
                        lat: s.Lat,
                        lon: s.Lon,
                        speedMs: s.SpeedMs,
                        isLive: effLive);

                    foreach (var ev in exitEvs)
                    {
                        ApplyExitEventLocked(ev);
                        if (ev.HasBenchmark &&
                            ev.IsLive &&
                            ev.PredTotalDeltaS.HasValue &&
                            (nowMono - _lastCueMono) >= MinCueIntervalS)
                        {
                            _lastCueMono = nowMono;
                            cuesToPlay.Add(ev.PredTotalDeltaS.Value);
                        }
                    }

                    foreach (var cev in compEvs)
                        ApplyCompleteEventLocked(cev);

                    OverlayHub.OnVehicleSample(
                        timeS: s.TimeS,
                        currDistM: engine.CurrentDistM,
                        speedMs: s.SpeedMs,
                        throttlePct: s.ThrottlePct,
                        brakePct: s.BrakePct,
                        clutchPct: s.ClutchPct,
                        lapNum: engine.LapNum,
                        exitEvents: exitEvs,
                        completeEvents: compEvs,
                        benchmarkStore: engine.BenchmarkStore,
                        isLive: s.IsLive,
                        steeringDeg: s.SteeringDeg,
                        slideFlPct: s.SlideFlPct,
                        slideFrPct: s.SlideFrPct,
                        slideRlPct: s.SlideRlPct,
                        slideRrPct: s.SlideRrPct,
                        liveTurnDeltas: engine.ComputeLiveTurnDeltas());
                }
            }

            foreach (double deltaS in cuesToPlay)
                Audio.PlayTurnCue(deltaS);
        }

        public void OnGazeSamples(string _sessionKey, List<DecodedGazeSample> samples)
        {
            if (samples == null || samples.Count == 0)
                return;

            lock (_lock)
            {
                _lastGazeMono = NowMonotonic();
                _gazeSamplesReceived += samples.Count;
                for (int idx = 0; idx < samples.Count; idx++)
                {
                    var gs = samples[idx];
                    if (gs.GazeValid)
                        _gazeValidReceived++;
                    _lastGazeValid = gs.GazeValid;
                    OverlayHub.OnGazeSample(
                        gazeX: gs.GazeX,
                        gazeY: gs.GazeY,
                        gazeValid: gs.GazeValid,
                        isLive: gs.IsLive || idx == samples.Count - 1);
                }
            }
        }

        public Dictionary<string, object> HealthStatus()
        {
            double now = NowMonotonic();
            lock (_lock)
            {
                return new Dictionary<string, object>
                {
                    ["session_active"] = _activeSessionKey != null,
                    ["telemetry_samples_received"] = _samplesReceived,
                    ["telemetry_age_s"] = _lastPacketMono > 0.0 ? Math.Round(now - _lastPacketMono, 3) : (object)null,
                    ["gaze_samples_received"] = _gazeSamplesReceived,
                    ["gaze_valid_received"] = _gazeValidReceived,
                    ["last_gaze_valid"] = _lastGazeValid,
                    ["gaze_age_s"] = _lastGazeMono > 0.0 ? Math.Round(now - _lastGazeMono, 3) : (object)null,
                };
            }
        }

        public UiSnapshot Snapshot()
        {
            lock (_lock)
            {
                var metaLower = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var kvp in _activeMetadata)
                    metaLower[(kvp.Key ?? "").Trim()] = kvp.Value ?? "";

                string GetMeta(string k) => metaLower.TryGetValue(k, out string v) ? (v ?? "").Trim() : "";

                var rows = new List<TurnUiRow>(_turnRows.Count);
                foreach (var r in _turnRows.Values)
                    rows.Add(r.Clone());
                rows.Sort((a, b) => a.TurnIndex.CompareTo(b.TurnIndex));

                return new UiSnapshot
                {
                    SessionActive = _activeSessionKey != null,
                    DriverName = GetMeta("driver name"),
                    TrackName = GetMeta("track name"),
                    League = GetMeta("league"),
                    ClassName = GetMeta("class"),
                    LapNum = _engine != null ? _engine.LapNum : 0,
                    SamplesReceived = _samplesReceived,
                    ReconnectCount = _reconnectCount,
                    TrackStatus = _trackStatus,
                    TrackError = _trackError,
                    LastExitEvent = _lastExitEvent,
                    TurnRows = rows,
                    LastPacketMono = _lastPacketMono,
                    GazeSamplesReceived = _gazeSamplesReceived,
                    GazeValidReceived = _gazeValidReceived,
                    LastGazeMono = _lastGazeMono,
                    LastGazeValid = _lastGazeValid,
                };
            }
        }
    }
}
