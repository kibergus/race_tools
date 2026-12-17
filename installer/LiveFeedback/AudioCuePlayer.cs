using System;
using System.Buffers.Binary;
using System.IO;
using System.Media;
using System.Text;

namespace BrBrDbTelemetry.LiveFeedback
{
    public sealed class AudioCuePlayer : IDisposable
    {
        public const int DefaultSampleRate = 44100;
        public const double DefaultFHighHz = 1200.0;
        public const double DefaultFLowHz = 240.0;
        public const double DefaultMaxLossS = 0.50;
        public const double DefaultDurationS = 0.16;
        public const double DefaultNewBestThresholdS = -0.015;

        private readonly object _lock = new object();
        private SoundPlayer _activePlayer;

        public int SampleRate { get; }
        public double Volume { get; private set; }
        public double FHigh { get; }
        public double FLow { get; }
        public double MaxLossS { get; private set; }
        public double DurationS { get; }
        public double NewBestThresholdS { get; }

        public AudioCuePlayer(
            int sampleRate = DefaultSampleRate,
            double volume = 0.7,
            double fHigh = DefaultFHighHz,
            double fLow = DefaultFLowHz,
            double maxLossS = DefaultMaxLossS,
            double durationS = DefaultDurationS,
            double newBestThresholdS = DefaultNewBestThresholdS)
        {
            SampleRate = sampleRate;
            Volume = Math.Max(0.0, Math.Min(1.0, volume));
            FHigh = fHigh;
            FLow = fLow;
            MaxLossS = Math.Max(0.05, maxLossS);
            DurationS = durationS;
            NewBestThresholdS = newBestThresholdS;
        }

        public void SetVolume(double volume)
        {
            lock (_lock)
            {
                Volume = double.IsFinite(volume) ? Math.Max(0.0, Math.Min(1.0, volume)) : 0.0;
            }
        }

        public void SetMaxLossS(double maxLossS)
        {
            lock (_lock)
            {
                if (double.IsFinite(maxLossS))
                    MaxLossS = Math.Max(0.05, maxLossS);
            }
        }

        public static double LossToFrequencyHz(
            double deltaS,
            double fHigh = DefaultFHighHz,
            double fLow = DefaultFLowHz,
            double maxLossS = DefaultMaxLossS)
        {
            double u;
            if (maxLossS <= 0.0)
                u = deltaS <= 0.0 ? 0.0 : 1.0;
            else
                u = Math.Min(1.0, Math.Max(0.0, deltaS / maxLossS));

            return fHigh * Math.Pow(fLow / fHigh, u);
        }

        public static short[] SynthesizeTonePcm(
            double freqHz,
            double durationS = DefaultDurationS,
            double volume = 0.8,
            int sampleRate = DefaultSampleRate)
        {
            double vol = Math.Min(1.0, Math.Max(0.0, volume));
            int nSamples = Math.Max(1, (int)Math.Round(durationS * sampleRate));
            var pcm = new short[nSamples];
            if (vol <= 0.0 || freqHz <= 0.0)
                return pcm;

            var raw = new double[nSamples];
            double w = 2.0 * Math.PI * freqHz;
            double peak = 0.0;
            for (int i = 0; i < nSamples; i++)
            {
                double t = (double)i / sampleRate;
                double val = Math.Sin(w * t) + 0.30 * Math.Sin(2.0 * w * t) + 0.12 * Math.Sin(3.0 * w * t);
                raw[i] = val;
                double abs = Math.Abs(val);
                if (abs > peak)
                    peak = abs;
            }

            if (peak > 0.0)
            {
                for (int i = 0; i < nSamples; i++)
                    raw[i] /= peak;
            }

            int nAttack = Math.Min(nSamples / 3, Math.Max(1, (int)Math.Round(0.008 * sampleRate)));
            int nRelease = Math.Min(nSamples - nAttack, Math.Max(1, (int)Math.Round(0.045 * sampleRate)));

            for (int i = 0; i < nSamples; i++)
            {
                double env = 1.0;
                if (i < nAttack && nAttack > 0)
                    env = 0.5 * (1.0 - Math.Cos(Math.PI * i / nAttack));
                else if (i >= nSamples - nRelease && nRelease > 0)
                {
                    int relIdx = i - (nSamples - nRelease);
                    env = 0.5 * (1.0 + Math.Cos(Math.PI * (relIdx + 1.0) / nRelease));
                }

                double scaled = raw[i] * env * vol * 32767.0;
                if (scaled > 32767.0) scaled = 32767.0;
                if (scaled < -32768.0) scaled = -32768.0;
                pcm[i] = (short)Math.Round(scaled);
            }

            return pcm;
        }

        public static short[] SynthesizeChirpPcm(
            double note1Hz = 880.0,
            double note2Hz = 1318.5,
            double dur1S = 0.065,
            double dur2S = 0.095,
            double gapS = 0.010,
            double volume = 0.8,
            int sampleRate = DefaultSampleRate)
        {
            short[] first = SynthesizeTonePcm(note1Hz, dur1S, volume, sampleRate);
            int nGap = Math.Max(0, (int)Math.Round(gapS * sampleRate));
            short[] second = SynthesizeTonePcm(note2Hz, dur2S, volume, sampleRate);

            var combined = new short[first.Length + nGap + second.Length];
            Array.Copy(first, 0, combined, 0, first.Length);
            Array.Copy(second, 0, combined, first.Length + nGap, second.Length);
            return combined;
        }

        public static byte[] BuildWavBytes(short[] pcm, int sampleRate = DefaultSampleRate)
        {
            int dataBytes = pcm.Length * 2;
            var wav = new byte[44 + dataBytes];
            var span = wav.AsSpan();

            Encoding.ASCII.GetBytes("RIFF").CopyTo(span.Slice(0, 4));
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(4, 4), 36 + dataBytes);
            Encoding.ASCII.GetBytes("WAVE").CopyTo(span.Slice(8, 4));
            Encoding.ASCII.GetBytes("fmt ").CopyTo(span.Slice(12, 4));
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(16, 4), 16);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(20, 2), 1); // PCM
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(22, 2), 1); // Mono
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(24, 4), sampleRate);
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(28, 4), sampleRate * 2);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(32, 2), 2);
            BinaryPrimitives.WriteInt16LittleEndian(span.Slice(34, 2), 16);
            Encoding.ASCII.GetBytes("data").CopyTo(span.Slice(36, 4));
            BinaryPrimitives.WriteInt32LittleEndian(span.Slice(40, 4), dataBytes);

            for (int i = 0; i < pcm.Length; i++)
                BinaryPrimitives.WriteInt16LittleEndian(span.Slice(44 + i * 2, 2), pcm[i]);

            return wav;
        }

        public void PlayPcm(short[] pcm)
        {
            if (pcm == null || pcm.Length == 0)
                return;

            lock (_lock)
            {
                if (Volume <= 0.0)
                    return;

                try
                {
                    byte[] wav = BuildWavBytes(pcm, SampleRate);
                    var ms = new MemoryStream(wav, writable: false);
                    var next = new SoundPlayer(ms);
                    var prev = _activePlayer;
                    _activePlayer = next;
                    try { prev?.Stop(); } catch { }
                    try { prev?.Dispose(); } catch { }
                    next.Play();
                }
                catch
                {
                    // Never crash telemetry loop if audio device is unavailable.
                }
            }
        }

        public void PlayToneHz(double freqHz)
        {
            double vol;
            double dur;
            int sr;
            lock (_lock)
            {
                if (Volume <= 0.0)
                    return;
                vol = Volume;
                dur = DurationS;
                sr = SampleRate;
            }
            PlayPcm(SynthesizeTonePcm(freqHz, dur, vol, sr));
        }

        public void PlayNewBest()
        {
            double vol;
            int sr;
            lock (_lock)
            {
                if (Volume <= 0.0)
                    return;
                vol = Volume;
                sr = SampleRate;
            }
            PlayPcm(SynthesizeChirpPcm(volume: vol, sampleRate: sr));
        }

        public void PlayTurnCue(double deltaS, double? newBestThresholdS = null, double? maxLossS = null)
        {
            double thresh;
            double effMax;
            double fHigh;
            double fLow;
            lock (_lock)
            {
                if (Volume <= 0.0)
                    return;
                thresh = newBestThresholdS ?? NewBestThresholdS;
                effMax = maxLossS ?? MaxLossS;
                fHigh = FHigh;
                fLow = FLow;
            }

            if (deltaS < thresh)
            {
                PlayNewBest();
            }
            else
            {
                double freq = LossToFrequencyHz(deltaS, fHigh, fLow, effMax);
                PlayToneHz(freq);
            }
        }

        public void Stop()
        {
            lock (_lock)
            {
                if (_activePlayer != null)
                {
                    try { _activePlayer.Stop(); } catch { }
                    try { _activePlayer.Dispose(); } catch { }
                    _activePlayer = null;
                }
            }
        }

        public void Dispose() => Stop();
    }
}
