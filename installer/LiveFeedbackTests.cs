using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using BrBrDbTelemetry.LiveFeedback;

namespace BrBrDbTelemetry
{
    internal static class LiveFeedbackTests
    {
        private static Action<bool, string> _assert;

        public static void RunAll(Action<string, Action> runTest, Action<bool, string> assertFn)
        {
            _assert = assertFn;
            runTest("TestLiveFeedbackConfigDefaultsAndPersistence", TestLiveFeedbackConfigDefaultsAndPersistence);
            runTest("TestResolvePrimaryHttpSinkAndSyncLiveFeedbackSink", TestResolvePrimaryHttpSinkAndSyncLiveFeedbackSink);
            runTest("TestTrackLoaderParseAndOriginTransforms", TestTrackLoaderParseAndOriginTransforms);
            runTest("TestBrt1IncrementalDecoderVehicleAndGaze", TestBrt1IncrementalDecoderVehicleAndGaze);
            runTest("TestLiveFeedbackEngineTurnDeltaAndProjection", TestLiveFeedbackEngineTurnDeltaAndProjection);
            runTest("TestOverlayStateHubPayloads", TestOverlayStateHubPayloads);
            runTest("TestAudioCuePlayerSynthesisAndWav", TestAudioCuePlayerSynthesisAndWav);
            runTest("TestLiveStreamServerLoopbackEndToEnd", TestLiveStreamServerLoopbackEndToEnd);
        }

        private static void Assert(bool cond, string msg) => _assert(cond, msg);

        private static void TestLiveFeedbackConfigDefaultsAndPersistence()
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "LfCfgTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            try
            {
                string cfgPath = Path.Combine(tmpDir, "live_feedback_config.json");
                var defCfg = LiveFeedbackConfig.Load(cfgPath);
                Assert(defCfg.Enabled == false, "Live Feedback must be disabled by default.");
                Assert(defCfg.Port == 18922, "Default port must be 18922.");
                Assert(defCfg.Volume == 70, "Default volume must be 70.");
                Assert(Math.Abs(defCfg.MaxLossS - 0.5) < 1e-6, "Default max_loss_s must be 0.5.");

                var saved = new LiveFeedbackConfig
                {
                    Enabled = true,
                    Port = 19123,
                    Volume = 42,
                    MaxLossS = 0.75,
                };
                saved.Save(cfgPath);
                Assert(File.Exists(cfgPath), "Config file must be saved to disk.");

                var loaded = LiveFeedbackConfig.Load(cfgPath);
                Assert(loaded.Enabled == true, "Loaded Enabled should be true.");
                Assert(loaded.Port == 19123, "Loaded Port should be 19123.");
                Assert(loaded.Volume == 42, "Loaded Volume should be 42.");
                Assert(Math.Abs(loaded.MaxLossS - 0.75) < 1e-6, "Loaded MaxLossS should be 0.75.");
            }
            finally
            {
                try { Directory.Delete(tmpDir, true); } catch { }
            }
        }

        private static void TestResolvePrimaryHttpSinkAndSyncLiveFeedbackSink()
        {
            var cfg = new PluginConfig();
            cfg.sinks.Add(new SinkConfig
            {
                type = "http",
                enabled = true,
                server_address = "https://custom.example.com",
                api_key = "secret-key-1",
            });
            cfg.sinks.Add(new SinkConfig
            {
                type = "file",
                enabled = true,
                path = @"C:\Telemetry",
            });

            InstallManager.ResolvePrimaryHttpSink(new[] { cfg }, out string srvUrl, out string apiKey);
            Assert(srvUrl == "https://custom.example.com", "Should resolve primary remote HTTP server URL.");
            Assert(apiKey == "secret-key-1", "Should resolve primary remote HTTP API key.");

            bool changed = InstallManager.SyncLiveFeedbackSink(cfg, enabled: true, port: 18922);
            Assert(changed, "Enabling Live Feedback should add local HTTP sink.");
            Assert(cfg.sinks.Count == 3, "Should append local sink after existing sinks.");
            var lfSink = cfg.sinks[2];
            Assert(lfSink.type == "http", "Local sink type must be http.");
            Assert(lfSink.enabled == true, "Local sink must be enabled.");
            Assert(lfSink.server_address == "http://127.0.0.1:18922", "Local sink must point to 127.0.0.1:18922.");
            Assert(lfSink.max_retries == 0, "Local sink max_retries must be 0.");
            Assert(lfSink.buffer_duration_minutes == 0, "Local sink buffer_duration_minutes must be 0.");
            Assert(lfSink.api_key == "secret-key-1", "Local sink should inherit primary API key.");

            // Resolving primary HTTP sink must still ignore localhost Live Feedback sink
            InstallManager.ResolvePrimaryHttpSink(new[] { new PluginConfig
            {
                sinks = new List<SinkConfig> { lfSink, cfg.sinks[0] }
            } }, out string srvUrl2, out _);
            Assert(srvUrl2 == "https://custom.example.com", "Primary HTTP resolution must ignore localhost sinks.");

            // Port change updates existing local sink
            bool portChanged = InstallManager.SyncLiveFeedbackSink(cfg, enabled: true, port: 19200, previousPort: 18922);
            Assert(portChanged, "Changing port should update existing local sink.");
            Assert(cfg.sinks.Count == 3, "Port change must not duplicate local sink.");
            Assert(cfg.sinks[2].server_address == "http://127.0.0.1:19200", "Local sink address should update to new port.");

            // Disabling keeps sink in list with enabled = false
            bool disabledChanged = InstallManager.SyncLiveFeedbackSink(cfg, enabled: false, port: 19200);
            Assert(disabledChanged, "Disabling should mark local sink disabled.");
            Assert(cfg.sinks.Count == 3, "Disabling must keep sink visible in Sinks list.");
            Assert(cfg.sinks[2].enabled == false, "Local sink enabled flag must be false.");

            // On-disk roundtrip
            string tmpDir = Path.Combine(Path.GetTempPath(), "LfSyncTest_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tmpDir);
            try
            {
                string cfgFile = Path.Combine(tmpDir, "BrBrDbTelemetry.json");
                File.WriteAllText(cfgFile, ConfigHelper.Serialize(cfg), Encoding.UTF8);
                bool diskChanged = InstallManager.SyncLiveFeedbackSinkOnDisk(cfgFile, enabled: true, port: 19200);
                Assert(diskChanged, "SyncLiveFeedbackSinkOnDisk should re-enable sink on disk.");
                var reloaded = ConfigHelper.Deserialize(File.ReadAllText(cfgFile, Encoding.UTF8));
                Assert(reloaded.sinks.Count == 3 && reloaded.sinks[2].enabled, "Reloaded disk config must have enabled local sink.");
            }
            finally
            {
                try { Directory.Delete(tmpDir, true); } catch { }
            }
        }

        private static void TestTrackLoaderParseAndOriginTransforms()
        {
            string rfPayload = @"{
                ""track_name"": ""Buckmore Park"",
                ""lap_length"": 829.29,
                ""origin"": {
                    ""lat"": 51.343194,
                    ""lon"": 0.501867,
                    ""heading"": 0.0,
                    ""simulator"": ""rfactor"",
                    ""z_north_sign"": 1,
                    ""correction"": { ""north_m"": -70.0, ""east_m"": -56.0, ""angle_deg"": -2.0 }
                },
                ""center_line"": [
                    { ""lat"": 51.34255, ""lon"": 0.50107, ""dist"": 0.0 },
                    { ""lat"": 51.34265, ""lon"": 0.50117, ""dist"": 20.0 }
                ],
                ""turns"": [
                    { ""name"": ""Conway's"", ""start"": 38.04, ""end"": 114.94, ""apex"": [65.76, 101.34] }
                ]
            }";

            var track = TrackLoader.ParseTrackPayload(rfPayload, league: "kartsim");
            Assert(track.TrackName == "Buckmore Park", "Track name should parse.");
            Assert(track.Origin != null, "Server origin must be parsed.");
            Assert(track.Origin.ZNorthSign == 1, "rfactor z_north_sign should be +1.");
            Assert(Math.Abs(track.Origin.Correction.NorthM - (-70.0)) < 1e-6, "Correction NorthM should parse.");
            Assert(track.Turns.Count == 1 && track.Turns[0].Apexes.Length == 2, "Turn and apexes should parse.");

            var (lat0, lon0) = track.Origin.ToGps(0.0, 0.0);
            Assert(lat0 < track.Origin.Lat && lon0 < track.Origin.Lon, "rfactor origin (0,0) should shift by (-70m N, -56m E).");

            string acPayload = @"{
                ""track_name"": ""Monza"",
                ""lap_length"": 5752.888,
                ""origin"": {
                    ""lat"": 45.61389,
                    ""lon"": 9.28624,
                    ""heading"": 0.0,
                    ""simulator"": ""assetto_corsa"",
                    ""z_north_sign"": -1,
                    ""correction"": { ""north_m"": 819.5, ""east_m"": -33.0, ""angle_deg"": -0.21 }
                },
                ""center_line"": [],
                ""turns"": []
            }";
            var acTrack = TrackLoader.ParseTrackPayload(acPayload, league: "acevo");
            Assert(acTrack.Origin != null && acTrack.Origin.ZNorthSign == -1, "AC origin z_north_sign should be -1.");
            var (latNegZ, _) = acTrack.Origin.ToGps(0.0, -100.0);
            var (latPosZ, _) = acTrack.Origin.ToGps(0.0, 100.0);
            Assert(latNegZ > latPosZ, "For AC z_north_sign=-1, -Z must move North (higher latitude).");

            // Metadata origin overrides lat/lon while preserving server correction & z_north_sign
            var meta = new Dictionary<string, string>
            {
                ["Track Origin Latitude"] = "45.700000",
                ["Track Origin Longitude"] = "9.300000",
            };
            var resolved = TrackLoader.ResolveTrackOrigin(acTrack, "acevo", meta);
            Assert(Math.Abs(resolved.Lat - 45.7) < 1e-6, "Metadata Track Origin Latitude should override lat.");
            Assert(resolved.ZNorthSign == -1, "Resolved origin must retain z_north_sign=-1.");
            Assert(Math.Abs(resolved.Correction.NorthM - 819.5) < 1e-6, "Resolved origin must retain server correction.");
        }

        private static byte[] BuildBrt1Chunk(byte chunkType, byte[] payload)
        {
            var buf = new byte[3 + payload.Length];
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan(0, 2), (ushort)payload.Length);
            buf[2] = chunkType;
            Buffer.BlockCopy(payload, 0, buf, 3, payload.Length);
            return buf;
        }

        private static byte[] BuildBrt1Stream(
            Dictionary<string, string> meta,
            List<(string Name, double Scale)> channels,
            double[][] rows)
        {
            using var ms = new MemoryStream();
            ms.Write(BuildBrt1Chunk(Brt1IncrementalDecoder.ChunkMagic, Encoding.ASCII.GetBytes("BRT1")));

            var docObj = new
            {
                metadata = meta,
                channels = channels.ConvertAll(c => new { name = c.Name, scale = c.Scale }),
            };
            byte[] metaBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(docObj));
            ms.Write(BuildBrt1Chunk(Brt1IncrementalDecoder.ChunkMetadata, metaBytes));

            int numCh = channels.Count;
            if (rows.Length > 0)
            {
                var baseBuf = new byte[numCh * 8];
                for (int c = 0; c < numCh; c++)
                    BinaryPrimitives.WriteDoubleLittleEndian(baseBuf.AsSpan(c * 8, 8), rows[0][c]);
                ms.Write(BuildBrt1Chunk(Brt1IncrementalDecoder.ChunkBaseline, baseBuf));

                double[] tracked = (double[])rows[0].Clone();
                for (int r = 1; r < rows.Length; r++)
                {
                    var deltaBuf = new byte[numCh * 2];
                    for (int c = 0; c < numCh; c++)
                    {
                        double val = rows[r][c];
                        short q;
                        if (double.IsNaN(val))
                        {
                            q = Brt1IncrementalDecoder.NanSentinel;
                            tracked[c] = double.NaN;
                        }
                        else if (double.IsNaN(tracked[c]))
                        {
                            q = (short)Math.Round(val / channels[c].Scale);
                            tracked[c] = q * channels[c].Scale;
                        }
                        else
                        {
                            q = (short)Math.Round((val - tracked[c]) / channels[c].Scale);
                            tracked[c] += q * channels[c].Scale;
                        }
                        BinaryPrimitives.WriteInt16LittleEndian(deltaBuf.AsSpan(c * 2, 2), q);
                    }
                    ms.Write(BuildBrt1Chunk(Brt1IncrementalDecoder.ChunkDelta, deltaBuf));
                }
            }

            ms.Write(BuildBrt1Chunk(Brt1IncrementalDecoder.ChunkEos, Array.Empty<byte>()));
            return ms.ToArray();
        }

        private static void TestBrt1IncrementalDecoderVehicleAndGaze()
        {
            byte[] rawVeh = BuildBrt1Stream(
                new Dictionary<string, string>
                {
                    ["Session ID"] = "sess-42",
                    ["Track name"] = "Test Track",
                },
                new List<(string, double)>
                {
                    ("Time", 0.001),
                    ("x", 0.001),
                    ("z", 0.001),
                    ("Speed", 0.01),
                    ("Throttle", 0.1),
                },
                new[]
                {
                    new[] { 10.0, 1.0, 2.0, 20.0, 80.0 },
                    new[] { 10.1, 1.5, 2.5, 21.0, double.NaN },
                    new[] { 10.2, 2.0, 3.0, 22.0, 90.0 },
                });

            var dec = new Brt1IncrementalDecoder();
            var samples = new List<DecodedSample>();
            Dictionary<string, string> seenMeta = null;
            bool eosSeen = false;

            // Feed in tiny 7-byte slices to verify incremental framing
            for (int i = 0; i < rawVeh.Length; i += 7)
            {
                int len = Math.Min(7, rawVeh.Length - i);
                dec.Feed(rawVeh.AsSpan(i, len));
                var (m, s, eos) = dec.PopChunks();
                if (m != null) seenMeta = m;
                samples.AddRange(s);
                if (eos) eosSeen = true;
            }

            Assert(seenMeta != null, "Metadata should be emitted.");
            Assert(Brt1IncrementalDecoder.ComputeSessionKey(seenMeta) == "id:sess-42", "Session key should match Session ID.");
            Assert(eosSeen, "EOS should be detected.");
            Assert(samples.Count == 3, $"Expected 3 decoded vehicle samples, got {samples.Count}.");
            Assert(!samples[1].ThrottlePct.HasValue, "NAN_SENTINEL should decode to null.");
            Assert(Math.Abs((samples[2].ThrottlePct ?? 0.0) - 90.0) < 0.2, "Throttle should recover after NaN.");

            byte[] rawGaze = BuildBrt1Stream(
                new Dictionary<string, string> { ["stream"] = "tobii_gaze", ["Session ID"] = "sess-42" },
                new List<(string, double)> { ("Time", 0.001), ("Gaze X", 0.0001), ("Gaze Y", 0.0001) },
                new[]
                {
                    new[] { 1.0, 0.5, 0.4 },
                    new[] { 1.02, double.NaN, double.NaN },
                });
            var gazeDec = new Brt1IncrementalDecoder();
            gazeDec.Feed(rawGaze);
            gazeDec.PopChunks();
            var gazeSamples = gazeDec.PopGazeSamples();
            Assert(gazeSamples.Count == 2, "Should decode 2 gaze samples.");
            Assert(gazeSamples[0].GazeValid && Math.Abs((gazeSamples[0].GazeX ?? 0.0) - 0.5) < 1e-3, "First gaze sample valid.");
            Assert(!gazeSamples[1].GazeValid, "NaN gaze sample must be invalid.");
        }

        private static TrackData BuildSyntheticCircularTrack(double radiusM = 100.0, int nPts = 200)
        {
            double lapLen = 2.0 * Math.PI * radiusM;
            double originLat = 51.0;
            double originLon = 0.0;
            var (mLat, mLon) = TrackOrigin.Wgs84MetersPerDegree(originLat);

            var clLat = new double[nPts];
            var clLon = new double[nPts];
            var clDist = new double[nPts];
            for (int i = 0; i < nPts; i++)
            {
                double dist = lapLen * i / nPts;
                double theta = dist / radiusM;
                double northM = radiusM * Math.Sin(theta);
                double eastM = radiusM * Math.Cos(theta);
                clLat[i] = originLat + northM / mLat;
                clLon[i] = originLon + eastM / mLon;
                clDist[i] = dist;
            }

            double t0Start = 0.1 * lapLen;
            double t0End = 0.3 * lapLen;
            double t1Start = 0.6 * lapLen;
            double t1End = 0.8 * lapLen;

            var turns = new List<TurnDef>
            {
                new TurnDef(0, "Turn 1", t0Start, t0End, t1Start, t0End - t0Start, t1Start - t0End, new[] { 0.2 * lapLen }),
                new TurnDef(1, "Turn 2", t1Start, t1End, t0Start, t1End - t1Start, (lapLen - t1End) + t0Start, new[] { 0.7 * lapLen }),
            };

            return new TrackData(
                trackName: "Synthetic Oval",
                lapLength: lapLen,
                clLat: clLat,
                clLon: clLon,
                clDist: clDist,
                cosLatTrack: Math.Cos(originLat * (Math.PI / 180.0)),
                refLat: originLat,
                refLon: originLon,
                maxDistM: 5000.0,
                origin: new TrackOrigin(originLat, originLon, 0.0, 1, TrackCorrection.Zero),
                turns: turns);
        }

        private static void TestLiveFeedbackEngineTurnDeltaAndProjection()
        {
            var track = BuildSyntheticCircularTrack();
            var engine = new LiveFeedbackEngine(track);
            double radius = 100.0;
            double lapLen = track.LapLength;
            var (mLat, mLon) = TrackOrigin.Wgs84MetersPerDegree(51.0);

            // Check S/F wraparound projection
            double dEnd = lapLen - 2.0;
            double thEnd = dEnd / radius;
            double? projEnd = LiveFeedbackEngine.ProjectToCenterline(
                51.0 + radius * Math.Sin(thEnd) / mLat,
                radius * Math.Cos(thEnd) / mLon,
                track,
                prevDist: 5.0);
            Assert(projEnd.HasValue && projEnd.Value > lapLen - 10.0, "Projection across S/F wraparound should succeed.");

            void DriveLap(double speedMs, ref double simT, out List<TurnExitEvent> exits, out List<TurnCompleteEvent> completes)
            {
                exits = new List<TurnExitEvent>();
                completes = new List<TurnCompleteEvent>();
                double dt = 0.25;
                int steps = (int)Math.Ceiling((lapLen / speedMs) / dt) + 4;
                for (int s = 0; s < steps; s++)
                {
                    double dist = LiveFeedbackEngine.PosMod(s * speedMs * dt, lapLen);
                    double theta = dist / radius;
                    double lat = 51.0 + (radius * Math.Sin(theta)) / mLat;
                    double lon = (radius * Math.Cos(theta)) / mLon;
                    var (ex, cp) = engine.ProcessSample(simT, lat: lat, lon: lon, speedMs: speedMs, isLive: true);
                    exits.AddRange(ex);
                    completes.AddRange(cp);
                    simT += dt;
                }
            }

            double t = 0.0;
            DriveLap(20.0, ref t, out var ex1, out var cp1);
            Assert(ex1.Count >= 2, "Lap 1 should trigger turn exits.");
            Assert(ex1[0].HasBenchmark == false, "First pass has no benchmark.");
            Assert(cp1.Count >= 1, "Lap 1 should complete turn 0 straight.");

            // Slower lap -> positive loss
            DriveLap(16.0, ref t, out var ex2, out var cp2);
            Assert(ex2.Exists(e => e.HasBenchmark && (e.PredTotalDeltaS ?? 0.0) > 0.2), "Slower lap must predict positive time loss.");
            Assert(cp2.Exists(c => c.HasPrevBenchmark && (c.ActualTotalDeltaS ?? 0.0) > 0.2), "Slower lap must record positive actual time loss.");

            // Faster lap -> new best predicted
            DriveLap(25.0, ref t, out var ex3, out var cp3);
            Assert(ex3.Exists(e => e.HasBenchmark && e.IsNewBestPredicted), "Faster lap must predict new best.");
            Assert(cp3.Exists(c => c.BenchmarkUpdated), "Faster lap must update benchmark.");
        }

        private static void TestOverlayStateHubPayloads()
        {
            Assert(!string.IsNullOrEmpty(OverlayStateHub.OverlayHtml) && OverlayStateHub.OverlayHtml.Contains("EventSource(\"/events\")"),
                "Embedded overlay.html must be loaded.");

            var track = BuildSyntheticCircularTrack();
            var hub = new OverlayStateHub();
            hub.SetTrack(track);

            var (ch, initJson) = hub.RegisterClient();
            Assert(initJson.Contains("\"type\":\"init\"") && initJson.Contains("Synthetic Oval"), "Init payload should contain track info.");

            hub.OnGazeSample(0.45, 0.55, true, isLive: true);
            bool gotTick = ch.Reader.TryRead(out string trackMsg);
            Assert(gotTick, "Should broadcast SSE message on gaze.");
            Assert(trackMsg.Contains("\"valid\":true") || trackMsg.Contains("\"type\":\"track\""), "Broadcast message should be valid JSON.");

            hub.ResetBenchmarks();
            bool foundReset = false;
            while (ch.Reader.TryRead(out string msg))
            {
                if (msg.Contains("\"type\":\"reset\""))
                    foundReset = true;
            }
            Assert(foundReset, "ResetBenchmarks must broadcast reset message.");
            hub.UnregisterClient(ch);
            hub.CloseAllClients();
        }

        private static void TestAudioCuePlayerSynthesisAndWav()
        {
            double fHigh = AudioCuePlayer.LossToFrequencyHz(0.0);
            double fLow = AudioCuePlayer.LossToFrequencyHz(1.0);
            double fMid = AudioCuePlayer.LossToFrequencyHz(0.25);
            Assert(Math.Abs(fHigh - 1200.0) < 1e-6, "0s loss should map to 1200 Hz.");
            Assert(Math.Abs(fLow - 240.0) < 1e-6, "Max+ loss should map to 240 Hz.");
            Assert(fMid > fLow && fMid < fHigh, "Mid loss should lie strictly between 240 and 1200 Hz.");

            short[] tone = AudioCuePlayer.SynthesizeTonePcm(880.0, durationS: 0.1, volume: 0.8);
            Assert(tone.Length == 4410, "Tone sample count must match duration * sampleRate.");
            bool hasNonZero = false;
            foreach (short s in tone)
            {
                if (s != 0) { hasNonZero = true; break; }
            }
            Assert(hasNonZero, "Non-zero volume tone must contain non-zero samples.");

            short[] silent = AudioCuePlayer.SynthesizeTonePcm(880.0, durationS: 0.1, volume: 0.0);
            foreach (short s in silent)
                Assert(s == 0, "Zero volume tone must be completely silent.");

            short[] chirp = AudioCuePlayer.SynthesizeChirpPcm();
            byte[] wav = AudioCuePlayer.BuildWavBytes(chirp);
            Assert(wav.Length == 44 + chirp.Length * 2, "WAV byte length must be 44 + PCM bytes.");
            Assert(Encoding.ASCII.GetString(wav, 0, 4) == "RIFF", "WAV header must start with RIFF.");
            Assert(Encoding.ASCII.GetString(wav, 8, 4) == "WAVE", "WAV header must contain WAVE.");
        }

        private static void TestLiveStreamServerLoopbackEndToEnd()
        {
            var hub = new OverlayStateHub();
            var controller = new LiveFeedbackController(serverUrl: "https://example.invalid", overlayHub: hub);
            using var shutdownEvent = new ManualResetEventSlim(false);
            using var server = new LiveStreamServer(
                port: 0,
                onHeader: controller.OnHeader,
                onSamples: controller.OnSamples,
                onGazeSamples: controller.OnGazeSamples,
                overlayHub: hub,
                statusProvider: controller.HealthStatus,
                onShutdownRequest: () => shutdownEvent.Set());

            server.Start();
            int port = server.BoundPort;
            Assert(port > 0, "LiveStreamServer must bind an ephemeral loopback port.");
            Assert(LiveStreamServer.ProbeHealth(port), "/health endpoint must respond 200 on 127.0.0.1.");

            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            string overlayBody = http.GetStringAsync($"http://127.0.0.1:{port}/overlay").GetAwaiter().GetResult();
            Assert(overlayBody.Contains("BrBrDb OBS Telemetry Overlay"), "/overlay must serve HTML.");

            // Open SSE /events client
            using var sseClient = new TcpClient("127.0.0.1", port);
            using var sseStream = sseClient.GetStream();
            byte[] sseReq = Encoding.ASCII.GetBytes($"GET /events HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nAccept: text/event-stream\r\n\r\n");
            sseStream.Write(sseReq, 0, sseReq.Length);
            sseStream.ReadTimeout = 3000;

            using var sseReader = new StreamReader(sseStream, Encoding.UTF8, leaveOpen: true);
            string statusLine = sseReader.ReadLine();
            Assert(statusLine != null && statusLine.Contains("200"), "SSE /events must return 200 OK.");
            while (true)
            {
                string h = sseReader.ReadLine();
                if (string.IsNullOrEmpty(h)) break;
            }
            string initLine = sseReader.ReadLine();
            Assert(initLine != null && initLine.StartsWith("data: ") && initLine.Contains("\"type\":\"init\""), "SSE must send initial init payload.");

            // Send Brotli-compressed tobii_gaze BRT1 stream
            byte[] rawGaze = BuildBrt1Stream(
                new Dictionary<string, string> { ["stream"] = "tobii_gaze", ["Session ID"] = "e2e-gaze" },
                new List<(string, double)> { ("Time", 0.001), ("Gaze X", 0.0001), ("Gaze Y", 0.0001) },
                new[]
                {
                    new[] { 1.0, 0.35, 0.65 },
                    new[] { 1.02, 0.36, 0.66 },
                });

            byte[] brBytes;
            using (var msBr = new MemoryStream())
            {
                using (var br = new BrotliStream(msBr, CompressionLevel.Fastest, leaveOpen: true))
                    br.Write(rawGaze, 0, rawGaze.Length);
                brBytes = msBr.ToArray();
            }

            using (var req = new HttpRequestMessage(HttpMethod.Post, $"http://127.0.0.1:{port}/api/upload/stream"))
            {
                req.Content = new ByteArrayContent(brBytes);
                req.Content.Headers.TryAddWithoutValidation("Content-Encoding", "br");
                using var resp = http.SendAsync(req).GetAwaiter().GetResult();
                Assert((int)resp.StatusCode == 200, "Brotli POST /api/upload/stream must return 200.");
                string respJson = resp.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                Assert(respJson.Contains("\"samples\":2"), "Server must report 2 decoded samples.");
            }

            var health = controller.HealthStatus();
            Assert((int)health["gaze_valid_received"] == 2, "Controller must record 2 valid gaze samples.");

            // Read SSE tick line containing gaze valid=true
            bool sawGazeTick = false;
            for (int i = 0; i < 6; i++)
            {
                string line = sseReader.ReadLine();
                if (line != null && line.StartsWith("data: ") && line.Contains("\"valid\":true"))
                {
                    sawGazeTick = true;
                    break;
                }
            }
            Assert(sawGazeTick, "SSE /events must broadcast live gaze tick.");

            // Shutdown endpoint
            Assert(LiveStreamServer.RequestLocalShutdown(port), "POST /api/shutdown must return 200 from loopback.");
            Assert(shutdownEvent.Wait(TimeSpan.FromSeconds(2)), "Shutdown callback must fire.");
            server.Stop();
        }
    }
}
