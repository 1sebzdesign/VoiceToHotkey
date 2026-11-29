using System.Collections.Concurrent;
using System.IO;
using NAudio.Wave;
using VoiceToHotkey.Models;

namespace VoiceToHotkey.Services;

/// <summary>
/// Synthesizes and plays lightweight in-memory MMORPG-style audio cues for voice triggers
/// without relying on external sound asset files.
/// </summary>
public sealed class SoundFeedbackService : IDisposable
{
    public const int SampleRate = 44100;

    private readonly ConcurrentDictionary<(RpgSoundEffect Effect, int VolBucket), byte[]> _pcmCache = new();
    private readonly ConcurrentDictionary<WaveOut, byte> _activeOutputs = new();
    private volatile bool _disposed;

    public double MasterVolume { get; set; } = 0.65;

    public void PlayEffect(RpgSoundEffect effect)
    {
        if (_disposed || effect == RpgSoundEffect.None)
            return;

        double clampedVol = Math.Clamp(MasterVolume, 0.0, 1.0);
        if (clampedVol <= 0.01)
            return;

        int bucket = (int)Math.Round(clampedVol * 20);
        var pcm = _pcmCache.GetOrAdd((effect, bucket), _ => SynthesizePcm16(effect, bucket / 20.0));
        if (pcm.Length == 0)
            return;

        _ = Task.Run(() => PlayPcmNonBlocking(pcm));
    }

    private void PlayPcmNonBlocking(byte[] pcm)
    {
        if (_disposed)
            return;

        // Avoid flooding WaveOut handles if the user triggers rapid combos
        if (_activeOutputs.Count >= 6)
            return;

        WaveOut? output = null;
        RawSourceWaveStream? stream = null;
        try
        {
            var ms = new MemoryStream(pcm, writable: false);
            stream = new RawSourceWaveStream(ms, new WaveFormat(SampleRate, 16, 1));
            output = new WaveOut();
            _activeOutputs[output] = 0;

            output.PlaybackStopped += (_, _) =>
            {
                _activeOutputs.TryRemove(output, out _);
                try { output.Dispose(); } catch { }
                try { stream.Dispose(); } catch { }
            };

            output.Init(stream);
            output.Play();
        }
        catch
        {
            if (output is not null)
            {
                _activeOutputs.TryRemove(output, out _);
                try { output.Dispose(); } catch { }
            }
            try { stream?.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// Generates a 44.1 kHz 16-bit mono PCM buffer for the requested RPG sound effect.
    /// </summary>
    public static byte[] SynthesizePcm16(RpgSoundEffect effect, double volume = 0.65)
    {
        if (effect == RpgSoundEffect.None)
            return [];

        double vol = Math.Clamp(volume, 0.0, 1.0);
        double durationSec = effect switch
        {
            RpgSoundEffect.ArcaneChime => 0.24,
            RpgSoundEffect.FirePulse => 0.21,
            RpgSoundEffect.HealingAura => 0.34,
            RpgSoundEffect.TacticalRune => 0.15,
            _ => 0.20
        };

        int sampleCount = (int)(SampleRate * durationSec);
        var pcm = new byte[sampleCount * 2];

        // Deterministic PRNG for FirePulse soft ember texture
        uint rng = 0x9E3779B9u;

        for (int i = 0; i < sampleCount; i++)
        {
            double t = i / (double)SampleRate;
            double sample = 0.0;

            switch (effect)
            {
                case RpgSoundEffect.ArcaneChime:
                {
                    // Two-step crystalline harmonic fifth (A5 -> E6 shimmer)
                    double env1 = Math.Exp(-t * 16.0) * Math.Min(1.0, t / 0.005);
                    double env2 = t >= 0.045
                        ? Math.Exp(-(t - 0.045) * 14.0) * Math.Min(1.0, (t - 0.045) / 0.004)
                        : 0.0;
                    double tone1 = Math.Sin(2.0 * Math.PI * 880.0 * t) * 0.55
                                   + Math.Sin(2.0 * Math.PI * 1760.0 * t) * 0.20;
                    double tone2 = Math.Sin(2.0 * Math.PI * 1318.51 * t) * 0.60
                                   + Math.Sin(2.0 * Math.PI * 2637.02 * t) * 0.18;
                    sample = (tone1 * env1 + tone2 * env2) * 0.52;
                    break;
                }

                case RpgSoundEffect.FirePulse:
                {
                    // Warm ember whoosh + low-mid rising ignition core
                    double attack = Math.Min(1.0, t / 0.012);
                    double env = attack * Math.Exp(-t * 15.0);
                    double freq = 170.0 + (340.0 * (1.0 - Math.Exp(-t * 18.0)));
                    double body = Math.Sin(2.0 * Math.PI * freq * t) * 0.65
                                  + Math.Sin(2.0 * Math.PI * (freq * 1.5) * t) * 0.25;
                    rng ^= rng << 13;
                    rng ^= rng >> 17;
                    rng ^= rng << 5;
                    double noise = ((rng & 0xFFFF) / 32768.0) - 1.0;
                    double crackleEnv = Math.Exp(-t * 24.0) * 0.22;
                    sample = (body * env + noise * crackleEnv) * 0.58;
                    break;
                }

                case RpgSoundEffect.HealingAura:
                {
                    // Ascending warm major triad arpeggio (C5 - E5 - G5) with bell softness
                    sample += NoteSine(t, 0.000, 523.25, 11.5) * 0.42;
                    sample += NoteSine(t, 0.055, 659.25, 10.5) * 0.42;
                    sample += NoteSine(t, 0.110, 783.99, 9.0) * 0.48;
                    sample += NoteSine(t, 0.110, 1567.98, 13.0) * 0.14;
                    sample *= 0.62;
                    break;
                }

                case RpgSoundEffect.TacticalRune:
                {
                    // Tight metallic click + sharp tactical rune confirmation ping
                    double transient = Math.Exp(-t * 95.0) * Math.Sin(2.0 * Math.PI * 380.0 * t) * 0.45;
                    double pingEnv = Math.Min(1.0, t / 0.002) * Math.Exp(-t * 28.0);
                    double ping = (Math.Sin(2.0 * Math.PI * 1046.5 * t) * 0.60
                                   + Math.Sin(2.0 * Math.PI * 1567.98 * t) * 0.35) * pingEnv;
                    sample = (transient + ping) * 0.58;
                    break;
                }
            }

            short s16 = (short)Math.Clamp(sample * vol * 32767.0, short.MinValue, short.MaxValue);
            pcm[i * 2] = (byte)(s16 & 0xFF);
            pcm[i * 2 + 1] = (byte)((s16 >> 8) & 0xFF);
        }

        return pcm;
    }

    private static double NoteSine(double t, double startSec, double freq, double decayRate)
    {
        if (t < startSec)
            return 0.0;

        double dt = t - startSec;
        double attack = Math.Min(1.0, dt / 0.008);
        return attack * Math.Exp(-dt * decayRate) * Math.Sin(2.0 * Math.PI * freq * dt);
    }

    public void Dispose()
    {
        _disposed = true;
        foreach (var output in _activeOutputs.Keys.ToArray())
        {
            _activeOutputs.TryRemove(output, out _);
            try
            {
                output.Stop();
                output.Dispose();
            }
            catch
            {
                // Ignore audio device shutdown error
            }
        }
        _pcmCache.Clear();
    }
}
