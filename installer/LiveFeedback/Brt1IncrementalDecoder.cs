using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using System.Text.Json;

namespace BrBrDbTelemetry.LiveFeedback
{
    public sealed class DecodedSample
    {
        public double TimeS { get; init; }
        public double? X { get; init; }
        public double? Z { get; init; }
        public double? Lat { get; init; }
        public double? Lon { get; init; }
        public double? SpeedMs { get; init; }
        public bool IsLive { get; init; }
        public double? ThrottlePct { get; init; }
        public double? BrakePct { get; init; }
        public double? ClutchPct { get; init; }
        public double? SteeringDeg { get; init; }
        public double? SlideFlPct { get; init; }
        public double? SlideFrPct { get; init; }
        public double? SlideRlPct { get; init; }
        public double? SlideRrPct { get; init; }
    }

    public sealed class DecodedGazeSample
    {
        public double TimeS { get; init; }
        public double? GazeX { get; init; }
        public double? GazeY { get; init; }
        public bool GazeValid { get; init; }
        public bool IsLive { get; init; }
    }

    public sealed class Brt1IncrementalDecoder
    {
        public const byte ChunkMagic = 0x01;
        public const byte ChunkMetadata = 0x02;
        public const byte ChunkBaseline = 0x03;
        public const byte ChunkDelta = 0x04;
        public const byte ChunkEos = 0xFF;
        public const short NanSentinel = -32768;
        public const int BacklogBufferThresholdBytes = 256;

        private byte[] _buf = new byte[4096];
        private int _bufStart = 0;
        private int _bufEnd = 0;

        public bool MagicSeen { get; private set; }
        public Dictionary<string, string> Metadata { get; private set; }
        public string StreamName { get; private set; } = "";
        public List<Brt1Channel> Channels { get; private set; } = new List<Brt1Channel>();
        private double[] _scales = Array.Empty<double>();
        private double[] _tracked;
        public bool EosSeen { get; private set; }
        public int LastRowCount { get; private set; }

        private readonly List<DecodedGazeSample> _gazeSamples = new List<DecodedGazeSample>();

        private int _idxTime = -1;
        private int _idxX = -1;
        private int _idxZ = -1;
        private int _idxLat = -1;
        private int _idxLon = -1;
        private int _idxSpeed = -1;
        private int _idxThrottle = -1;
        private int _idxBrake = -1;
        private int _idxClutch = -1;
        private int _idxSteering = -1;
        private int _idxSlideFl = -1;
        private int _idxSlideFr = -1;
        private int _idxSlideRl = -1;
        private int _idxSlideRr = -1;
        private int _idxGazeX = -1;
        private int _idxGazeY = -1;
        private int _idxGazeUnfiltX = -1;
        private int _idxGazeUnfiltY = -1;
        private int _idxLeftGazeX = -1;
        private int _idxLeftGazeY = -1;
        private int _idxRightGazeX = -1;
        private int _idxRightGazeY = -1;

        public int BufferedBytes => _bufEnd - _bufStart;

        public static string ComputeSessionKey(IReadOnlyDictionary<string, string> metadata)
        {
            var metaLower = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (metadata != null)
            {
                foreach (var kvp in metadata)
                {
                    metaLower[(kvp.Key ?? "").Trim()] = kvp.Value ?? "";
                }
            }

            if (metaLower.TryGetValue("session id", out string sid) && !string.IsNullOrWhiteSpace(sid))
                return "id:" + sid.Trim().ToLowerInvariant();
            if (metaLower.TryGetValue("session_id", out sid) && !string.IsNullOrWhiteSpace(sid))
                return "id:" + sid.Trim().ToLowerInvariant();

            string GetPart(string key) =>
                metaLower.TryGetValue(key, out string v) ? (v ?? "").Trim().ToLowerInvariant() : "";

            return string.Join("|",
                GetPart("league"),
                GetPart("class"),
                GetPart("track name"),
                GetPart("driver name"),
                GetPart("session"),
                GetPart("date"),
                GetPart("time"));
        }

        public void Feed(ReadOnlySpan<byte> data)
        {
            if (data.IsEmpty)
                return;

            int len = _bufEnd - _bufStart;
            if (_bufEnd + data.Length > _buf.Length)
            {
                if (_bufStart > 0 && len + data.Length <= _buf.Length)
                {
                    Buffer.BlockCopy(_buf, _bufStart, _buf, 0, len);
                    _bufStart = 0;
                    _bufEnd = len;
                }
                else
                {
                    int newCap = Math.Max(_buf.Length * 2, len + data.Length);
                    var next = new byte[newCap];
                    if (len > 0)
                        Buffer.BlockCopy(_buf, _bufStart, next, 0, len);
                    _buf = next;
                    _bufStart = 0;
                    _bufEnd = len;
                }
            }

            data.CopyTo(_buf.AsSpan(_bufEnd));
            _bufEnd += data.Length;
        }

        public List<DecodedGazeSample> PopGazeSamples()
        {
            var copy = new List<DecodedGazeSample>(_gazeSamples);
            _gazeSamples.Clear();
            return copy;
        }

        public (Dictionary<string, string> NewMetadata, List<DecodedSample> Samples, bool EosReached) PopChunks()
        {
            Dictionary<string, string> newMeta = null;
            var samples = new List<DecodedSample>();
            LastRowCount = 0;

            while (BufferedBytes >= 3)
            {
                ushort length = BinaryPrimitives.ReadUInt16LittleEndian(_buf.AsSpan(_bufStart, 2));
                byte chunkType = _buf[_bufStart + 2];
                int totalLen = 3 + length;
                if (BufferedBytes < totalLen)
                    break;

                var payload = _buf.AsSpan(_bufStart + 3, length);
                _bufStart += totalLen;
                if (_bufStart == _bufEnd)
                {
                    _bufStart = 0;
                    _bufEnd = 0;
                }
                bool hasBacklog = BufferedBytes >= BacklogBufferThresholdBytes;

                if (chunkType == ChunkMagic)
                {
                    if (payload.Length != 4 ||
                        payload[0] != (byte)'B' ||
                        payload[1] != (byte)'R' ||
                        payload[2] != (byte)'T' ||
                        payload[3] != (byte)'1')
                    {
                        throw new InvalidOperationException("Invalid BRT1 magic payload.");
                    }
                    MagicSeen = true;
                }
                else if (chunkType == ChunkMetadata)
                {
                    if (!MagicSeen)
                        throw new InvalidOperationException("BRT1 metadata chunk received before magic chunk.");

                    using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(payload));
                    if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                        !doc.RootElement.TryGetProperty("metadata", out var metaEl) ||
                        metaEl.ValueKind != JsonValueKind.Object ||
                        !doc.RootElement.TryGetProperty("channels", out var chEl) ||
                        chEl.ValueKind != JsonValueKind.Array ||
                        chEl.GetArrayLength() == 0)
                    {
                        throw new InvalidOperationException("Invalid BRT1 metadata JSON structure.");
                    }

                    var parsedMeta = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var prop in metaEl.EnumerateObject())
                    {
                        parsedMeta[prop.Name] = JsonElementToString(prop.Value);
                    }

                    var parsedChannels = new List<Brt1Channel>();
                    var scales = new List<double>();
                    foreach (var item in chEl.EnumerateArray())
                    {
                        if (item.ValueKind != JsonValueKind.Object)
                            continue;
                        string chName = item.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String
                            ? nEl.GetString()
                            : "";
                        double chScale = item.TryGetProperty("scale", out var sEl) && sEl.ValueKind == JsonValueKind.Number
                            ? sEl.GetDouble()
                            : 0.001;
                        parsedChannels.Add(new Brt1Channel(chName, chScale));
                        scales.Add(chScale);
                    }

                    if (parsedChannels.Count == 0)
                        throw new InvalidOperationException("Invalid BRT1 metadata JSON structure.");

                    Metadata = parsedMeta;
                    StreamName = parsedMeta.TryGetValue("stream", out string sn)
                        ? (sn ?? "").Trim().ToLowerInvariant()
                        : "";
                    Channels = parsedChannels;
                    _scales = scales.ToArray();
                    _tracked = null;
                    UpdateChannelIndices();
                    newMeta = new Dictionary<string, string>(parsedMeta, StringComparer.OrdinalIgnoreCase);
                }
                else if (chunkType == ChunkBaseline)
                {
                    int numCh = _scales.Length;
                    int expected = numCh * 8;
                    if (numCh == 0 || length != expected)
                        throw new InvalidOperationException($"Invalid baseline chunk length {length} (expected {expected}).");

                    _tracked = new double[numCh];
                    for (int c = 0; c < numCh; c++)
                    {
                        _tracked[c] = BinaryPrimitives.ReadDoubleLittleEndian(payload.Slice(c * 8, 8));
                    }
                    LastRowCount++;
                    EmitTrackedSample(!hasBacklog, samples);
                }
                else if (chunkType == ChunkDelta)
                {
                    int numCh = _scales.Length;
                    int rowBytes = numCh * 2;
                    if (rowBytes == 0 || (length % rowBytes) != 0)
                        throw new InvalidOperationException($"Invalid delta chunk length {length} for {numCh} channels.");

                    if (_tracked == null)
                        continue;

                    int numRows = length / rowBytes;
                    for (int r = 0; r < numRows; r++)
                    {
                        int baseOff = r * rowBytes;
                        for (int c = 0; c < numCh; c++)
                        {
                            short qVal = BinaryPrimitives.ReadInt16LittleEndian(payload.Slice(baseOff + c * 2, 2));
                            if (qVal == NanSentinel)
                                _tracked[c] = double.NaN;
                            else if (double.IsNaN(_tracked[c]))
                                _tracked[c] = qVal * _scales[c];
                            else
                                _tracked[c] += qVal * _scales[c];
                        }
                        LastRowCount++;
                        bool isLastRow = (r == numRows - 1);
                        bool liveFlag = !hasBacklog && isLastRow;
                        EmitTrackedSample(liveFlag, samples);
                    }
                }
                else if (chunkType == ChunkEos)
                {
                    EosSeen = true;
                }
                else
                {
                    throw new InvalidOperationException($"Unknown BRT1 chunk type: 0x{chunkType:X2}");
                }
            }

            return (newMeta, samples, EosSeen);
        }

        private void EmitTrackedSample(bool isLive, List<DecodedSample> samples)
        {
            if (StreamName == "tobii_gaze")
            {
                var gs = ExtractGazeSample(isLive);
                if (gs != null)
                    _gazeSamples.Add(gs);
            }
            else if (string.IsNullOrEmpty(StreamName))
            {
                var sample = ExtractSample(isLive);
                if (sample != null)
                    samples.Add(sample);
            }
        }

        private void UpdateChannelIndices()
        {
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < Channels.Count; i++)
            {
                string key = (Channels[i].Name ?? "").Trim().ToLowerInvariant();
                map[key] = i;
            }

            int GetIdx(string k) => map.TryGetValue(k, out int idx) ? idx : -1;

            _idxTime = GetIdx("time");
            _idxX = GetIdx("x");
            _idxZ = GetIdx("z");
            _idxLat = GetIdx("latitude");
            _idxLon = GetIdx("longitude");
            _idxSpeed = GetIdx("speed");
            _idxThrottle = GetIdx("throttle");
            _idxBrake = GetIdx("brake");
            _idxClutch = GetIdx("clutch");

            _idxSteering = -1;
            foreach (string sk in new[] { "steering angle", "steering", "steering wheel angle (deg)" })
            {
                if (map.TryGetValue(sk, out int sIdx))
                {
                    _idxSteering = sIdx;
                    break;
                }
            }

            _idxSlideFl = GetIdx("slide pct fl");
            _idxSlideFr = GetIdx("slide pct fr");
            _idxSlideRl = GetIdx("slide pct rl");
            _idxSlideRr = GetIdx("slide pct rr");
            _idxGazeX = GetIdx("gaze x");
            _idxGazeY = GetIdx("gaze y");
            _idxGazeUnfiltX = GetIdx("gaze unfiltered x");
            _idxGazeUnfiltY = GetIdx("gaze unfiltered y");
            _idxLeftGazeX = GetIdx("left gaze x");
            _idxLeftGazeY = GetIdx("left gaze y");
            _idxRightGazeX = GetIdx("right gaze x");
            _idxRightGazeY = GetIdx("right gaze y");
        }

        private double? Opt(int idx)
        {
            if (_tracked == null || idx < 0 || idx >= _tracked.Length)
                return null;
            double v = _tracked[idx];
            return double.IsFinite(v) ? v : (double?)null;
        }

        private DecodedSample ExtractSample(bool isLive)
        {
            if (_tracked == null || _idxTime < 0 || _idxTime >= _tracked.Length)
                return null;
            double tVal = _tracked[_idxTime];
            if (!double.IsFinite(tVal))
                return null;

            return new DecodedSample
            {
                TimeS = tVal,
                X = Opt(_idxX),
                Z = Opt(_idxZ),
                Lat = Opt(_idxLat),
                Lon = Opt(_idxLon),
                SpeedMs = Opt(_idxSpeed),
                IsLive = isLive,
                ThrottlePct = Opt(_idxThrottle),
                BrakePct = Opt(_idxBrake),
                ClutchPct = Opt(_idxClutch),
                SteeringDeg = Opt(_idxSteering),
                SlideFlPct = Opt(_idxSlideFl),
                SlideFrPct = Opt(_idxSlideFr),
                SlideRlPct = Opt(_idxSlideRl),
                SlideRrPct = Opt(_idxSlideRr),
            };
        }

        private DecodedGazeSample ExtractGazeSample(bool isLive)
        {
            if (_tracked == null || _idxTime < 0 || _idxTime >= _tracked.Length)
                return null;
            double tVal = _tracked[_idxTime];
            if (!double.IsFinite(tVal))
                return null;

            double? gx = Opt(_idxGazeX);
            double? gy = Opt(_idxGazeY);
            if (!gx.HasValue || !gy.HasValue)
            {
                gx = Opt(_idxGazeUnfiltX);
                gy = Opt(_idxGazeUnfiltY);
            }
            if (!gx.HasValue || !gy.HasValue)
            {
                double? lx = Opt(_idxLeftGazeX);
                double? ly = Opt(_idxLeftGazeY);
                double? rx = Opt(_idxRightGazeX);
                double? ry = Opt(_idxRightGazeY);
                if (lx.HasValue && ly.HasValue && rx.HasValue && ry.HasValue)
                {
                    gx = 0.5 * (lx.Value + rx.Value);
                    gy = 0.5 * (ly.Value + ry.Value);
                }
                else if (lx.HasValue && ly.HasValue)
                {
                    gx = lx;
                    gy = ly;
                }
                else if (rx.HasValue && ry.HasValue)
                {
                    gx = rx;
                    gy = ry;
                }
            }

            bool valid = gx.HasValue && gy.HasValue;
            return new DecodedGazeSample
            {
                TimeS = tVal,
                GazeX = valid ? gx : null,
                GazeY = valid ? gy : null,
                GazeValid = valid,
                IsLive = isLive,
            };
        }

        private static string JsonElementToString(JsonElement el)
        {
            switch (el.ValueKind)
            {
                case JsonValueKind.String:
                    return el.GetString() ?? "";
                case JsonValueKind.Number:
                    return el.GetRawText();
                case JsonValueKind.True:
                    return "true";
                case JsonValueKind.False:
                    return "false";
                case JsonValueKind.Null:
                case JsonValueKind.Undefined:
                    return "";
                default:
                    return el.GetRawText();
            }
        }
    }
}
