using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using SherpaOnnx;
using VoiceToHotkey.Models;
using Vosk;

namespace VoiceToHotkey.Services;

public record MicrophoneDeviceInfo(int WaveInIndex, string Name);
public record VoiceDetectionEvent(VoiceCommandEntry Command, string MatchedPhrase, string DetectedLanguage, bool IsPartial);

public sealed class VoiceRecognitionService : IDisposable
{
    private const int SampleRate = 16000;
    private const int AudioBufferMs = 30;

    // Rolling live-window parameters for Moonshine v2 Spanish
    private const int PreRollSamples = 4000;        // 250 ms pre-roll so initial consonants ('r', 'c', 'f') are never clipped
    private const int MinSpeechDecodeSamples = 8800;// 550 ms minimum speech avoids sub-word decoder loops
    private const int StepDecodeSamples = 4480;     // Decode every 280 ms while speaking for fast partial triggers
    private const int MaxRollingSamples = 48000;    // Max 3.0 s active window so CPU decode always stays ~120-240ms
    private const int KeepOverlapSamples = 25600;   // Keep newest 1.6 s if continuous monologue exceeds 3.0 s
    private const int TrailingSilenceFlushSamples = 2400; // 150 ms pause triggers immediate end-of-phrase decode
    private const int FullResetSilenceSamples = 7200;     // 450 ms silence clears utterance buffer completely

    // Post-trigger anti-double-fire gate: absorbs trailing syllables of the SAME spoken word (measured in exact 16kHz samples)
    private const long MinCrossEngineLockoutMs = 380;
    private const int PostTriggerTailMinSamples = 4800;   // 300 ms minimum tail suppression
    private const int PostTriggerTailMaxSamples = 11200;  // 700 ms max cap even in loud rooms
    private const int QuietSamplesRequiredToReopen = 1440;// 90 ms of real inter-word breath/pause

    private readonly object _configLock = new();
    private readonly object _spanishDecodeLock = new();
    private readonly object _englishDecodeLock = new();
    private readonly ConcurrentDictionary<Guid, long> _lastTriggeredTicks = new();

    private long _lastAnyTriggerTick;
    private volatile bool _awaitingPostTriggerQuiet;
    private int _postTriggerElapsedSamples;
    private int _postTriggerQuietSamples;
    private string _lastEnglishPartial = string.Empty;
    private int _englishPartialStabilityCount;

    // Spanish: Moonshine v2 Base ES Quantized (Whisper-class real-word Latin American + Global Spanish accuracy!)
    private OfflineRecognizer? _spanishMoonshine;

    // Rolling speech state for Spanish Moonshine
    private readonly Queue<float> _preRollQueue = new(PreRollSamples + 1024);
    private readonly List<float> _activeSpeechBuffer = new(MaxRollingSamples + 4096);
    private bool _inSpeechSegment;
    private int _samplesSinceLastPartialDecode;
    private int _consecutiveSilenceSamples;
    private bool _flushedCurrentPause;
    private double _noiseFloorRms = 0.004;

    // English: Vosk Small EN (Constrained grammar recognizer on its own independent fast channel!)
    private Model? _englishModel;
    private VoskRecognizer? _englishRecognizer;

    private bool _hasSpanishCommands;
    private bool _hasEnglishCommands;
    private double _spanishSensitivity = 0.70;
    private double _noiseGateThreshold = 0.08;
    private int _englishGateHoldFrames;
    private CommandLanguage _activeLanguage = CommandLanguage.Spanish;

    private volatile bool _isLearningMode;
    private readonly object _learnLock = new();
    private List<byte>? _learnPcmBuffer;
    private int _learnSpeechFrames;
    private int _learnSilenceFrames;
    private const int LearnSampleMaxBytes = SampleRate * 2 * 3;

    private WaveIn? _waveIn;
    private Channel<byte[]>? _spanishChannel;
    private Channel<byte[]>? _englishChannel;
    private CancellationTokenSource? _workerCts;
    private Task? _spanishWorkerTask;
    private Task? _englishWorkerTask;

    private IReadOnlyList<VoiceCommandEntry> _activeCommands = [];
    private ListeningMode _listeningMode = ListeningMode.Continuous;
    private bool _isMuted;
    private bool _isPttHeld;
    private bool _wasGateOpen;

    public bool IsInitialized => _spanishMoonshine is not null && _englishModel is not null;
    public bool IsRunning { get; private set; }
    public bool TriggerOnPartialResults { get; set; } = true;

    public double SpanishSensitivity
    {
        get => _spanishSensitivity;
        set => _spanishSensitivity = Math.Clamp(value, 0.10, 1.00);
    }

    public double NoiseGateThreshold
    {
        get => _noiseGateThreshold;
        set => _noiseGateThreshold = Math.Clamp(value, 0.0, 0.60);
    }

    public bool IsLearningMode => _isLearningMode;

    /// <summary>
    /// Selects the single active recognition language (Spanish or English) so only one engine processes audio with zero cross-language interference.
    /// </summary>
    public CommandLanguage ActiveLanguage
    {
        get => _activeLanguage;
        set
        {
            var normalized = value == CommandLanguage.English ? CommandLanguage.English : CommandLanguage.Spanish;
            if (_activeLanguage == normalized)
                return;

            _activeLanguage = normalized;
            _awaitingPostTriggerQuiet = false;
            _postTriggerElapsedSamples = 0;
            _postTriggerQuietSamples = 0;

            DrainChannelReader(_spanishChannel?.Reader);
            DrainChannelReader(_englishChannel?.Reader);

            lock (_spanishDecodeLock)
            {
                ClearSpanishSpeechBuffer();
            }

            lock (_englishDecodeLock)
            {
                _englishRecognizer?.Reset();
                _lastEnglishPartial = string.Empty;
                _englishPartialStabilityCount = 0;
            }
        }
    }

    public ListeningMode ListeningMode
    {
        get => _listeningMode;
        set
        {
            _listeningMode = value;
            UpdateGateTransition();
        }
    }

    public bool IsMuted
    {
        get => _isMuted;
        set
        {
            _isMuted = value;
            UpdateGateTransition();
        }
    }

    public bool IsPushToTalkHeld
    {
        get => _isPttHeld;
        set
        {
            _isPttHeld = value;
            UpdateGateTransition();
        }
    }

    public bool IsActivelyListening =>
        IsRunning && !_isMuted && (_listeningMode == ListeningMode.Continuous || _isPttHeld);

    public event Action<double>? AudioLevelChanged;
    public event Action<string>? PartialTranscriptChanged;
    public event Action<VoiceDetectionEvent>? CommandDetected;
    public event Action<string>? EngineError;

    public static IReadOnlyList<MicrophoneDeviceInfo> GetAvailableMicrophones()
    {
        var list = new List<MicrophoneDeviceInfo>
        {
            new(-1, "Predeterminado del sistema")
        };

        var fullNames = new List<string>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var endpoint in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
                fullNames.Add(endpoint.FriendlyName);
        }
        catch
        {
            // Fallback to WaveIn short names
        }

        int count = WaveIn.DeviceCount;
        for (int i = 0; i < count; i++)
        {
            var caps = WaveIn.GetCapabilities(i);
            var matchedFull = fullNames.FirstOrDefault(fn =>
                fn.StartsWith(caps.ProductName, StringComparison.OrdinalIgnoreCase)) ?? caps.ProductName;
            list.Add(new MicrophoneDeviceInfo(i, matchedFull));
        }

        return list;
    }

    public async Task InitializeModelsAsync(string spanishModelPath, string englishModelPath)
    {
        await Task.Run(() =>
        {
            Vosk.Vosk.SetLogLevel(-1);

            lock (_configLock)
            {
                DisposeRecognizersLocked();

                var moonshineCfg = new OfflineRecognizerConfig();
                moonshineCfg.ModelConfig.Moonshine.Encoder = Path.Combine(spanishModelPath, "encoder_model.ort");
                moonshineCfg.ModelConfig.Moonshine.MergedDecoder = Path.Combine(spanishModelPath, "decoder_model_merged.ort");
                moonshineCfg.ModelConfig.Tokens = Path.Combine(spanishModelPath, "tokens.txt");
                moonshineCfg.ModelConfig.NumThreads = Math.Clamp(Environment.ProcessorCount / 2, 3, 6);
                moonshineCfg.ModelConfig.Provider = "cpu";
                moonshineCfg.ModelConfig.Debug = 0;

                _spanishMoonshine = new OfflineRecognizer(moonshineCfg);

                // Warmup ONNX session once so the very first spoken word has zero JIT cold-start penalty
                using (var warm = _spanishMoonshine.CreateStream())
                {
                    warm.AcceptWaveform(SampleRate, new float[6400]);
                    _spanishMoonshine.Decode(warm);
                }

                _englishModel = new Model(englishModelPath);

                RebuildRecognizersLocked();
            }
        });
    }

    public void UpdateCommands(IReadOnlyList<VoiceCommandEntry> commands)
    {
        lock (_configLock)
        {
            _activeCommands = commands.Where(c => c.IsEnabled && c.HasValidAction).ToList();
            if (IsInitialized)
                RebuildRecognizersLocked();
        }
    }

    /// <summary>
    /// Captures a short (~2.6s or early-end on pause) utterance and decodes it in Spanish (Moonshine)
    /// or open-vocabulary English (Vosk without grammar) to suggest a phonetic alias.
    /// </summary>
    public async Task<string> LearnPronunciationAsync(CommandLanguage language, CancellationToken ct = default)
    {
        if (!IsInitialized || !IsRunning || _isLearningMode)
            return string.Empty;

        lock (_learnLock)
        {
            _learnPcmBuffer = new List<byte>(LearnSampleMaxBytes);
            _learnSpeechFrames = 0;
            _learnSilenceFrames = 0;
        }

        _isLearningMode = true;
        byte[] captured;

        try
        {
            const int maxWaitMs = 2600;
            const int pollMs = 40;
            int elapsed = 0;

            while (elapsed < maxWaitMs && !ct.IsCancellationRequested)
            {
                await Task.Delay(pollMs, ct).ConfigureAwait(false);
                elapsed += pollMs;

                lock (_learnLock)
                {
                    // Finish early once >= ~330ms of speech is followed by ~300ms trailing silence
                    if (_learnSpeechFrames >= 11 && _learnSilenceFrames >= 10)
                        break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Return whatever was captured or empty if cancelled immediately
        }
        finally
        {
            _isLearningMode = false;
            lock (_learnLock)
            {
                captured = _learnPcmBuffer?.ToArray() ?? [];
                _learnPcmBuffer = null;
            }
        }

        if (ct.IsCancellationRequested || captured.Length < (SampleRate / 2))
            return string.Empty;

        return await Task.Run(() =>
        {
            if (language == CommandLanguage.Spanish)
            {
                if (_spanishMoonshine is null)
                    return string.Empty;

                int sampleCount = captured.Length / 2;
                var samples = new List<float>(sampleCount);
                for (int i = 0; i < sampleCount; i++)
                {
                    float s = (short)(captured[i * 2] | (captured[i * 2 + 1] << 8)) / 32768.0f;
                    samples.Add(s);
                }

                var audio = BuildNormalizedAudioWindow(samples);
                string raw;
                lock (_spanishDecodeLock)
                {
                    ClearSpanishSpeechBuffer();
                    using var stream = _spanishMoonshine.CreateStream();
                    stream.AcceptWaveform(SampleRate, audio);
                    _spanishMoonshine.Decode(stream);
                    raw = stream.Result?.Text?.Trim() ?? string.Empty;
                }

                var clean = CleanTranscriptText(raw);
                return CollapseRepeatedPhrases(clean);
            }
            else
            {
                if (_englishModel is null)
                    return string.Empty;

                var sb = new StringBuilder();
                lock (_englishDecodeLock)
                {
                    _englishRecognizer?.Reset();
                    _lastEnglishPartial = string.Empty;
                    _englishPartialStabilityCount = 0;

                    using var openRec = new VoskRecognizer(_englishModel, SampleRate);
                    int offset = 0;
                    const int step = 4096;
                    var temp = new byte[step];

                    while (offset < captured.Length)
                    {
                        int count = Math.Min(step, captured.Length - offset);
                        Buffer.BlockCopy(captured, offset, temp, 0, count);
                        if (openRec.AcceptWaveform(temp, count))
                        {
                            var part = CleanTranscriptText(ExtractJsonStringField(openRec.Result(), "text"));
                            if (!string.IsNullOrWhiteSpace(part))
                                sb.Append(' ').Append(part);
                        }
                        offset += count;
                    }

                    var finalPart = CleanTranscriptText(ExtractJsonStringField(openRec.FinalResult(), "text"));
                    if (!string.IsNullOrWhiteSpace(finalPart))
                        sb.Append(' ').Append(finalPart);
                }

                return CollapseRepeatedPhrases(CleanTranscriptText(sb.ToString()));
            }
        }, CancellationToken.None).ConfigureAwait(false);
    }

    public IReadOnlyList<string> GetUnknownEnglishWordsWarning(string englishPhrases)
    {
        var warnings = new List<string>();
        if (string.IsNullOrWhiteSpace(englishPhrases) || !IsInitialized)
            return warnings;

        var words = englishPhrases
            .Split([',', ';', '|', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(w => w.ToLowerInvariant())
            .Distinct();

        lock (_englishDecodeLock)
        {
            if (_englishModel is null)
                return warnings;

            foreach (var word in words)
            {
                if (_englishModel.FindWord(word) < 0)
                    warnings.Add(word);
            }
        }

        return warnings;
    }

    public void FeedPcm16ChunkForTesting(byte[] pcm16Buffer, int bytesRecorded)
    {
        if (ShouldSuppressPostTriggerTail(pcm16Buffer, bytesRecorded))
            return;

        if (_activeLanguage == CommandLanguage.Spanish && _hasSpanishCommands)
        {
            lock (_spanishDecodeLock)
            {
                ProcessSpanishRollingChunk(pcm16Buffer, bytesRecorded);
            }
        }
        else if (_activeLanguage == CommandLanguage.English && _hasEnglishCommands)
        {
            lock (_englishDecodeLock)
            {
                if (_englishRecognizer is not null)
                    ProcessEnglishVoskChunk(_englishRecognizer, pcm16Buffer, bytesRecorded);
            }
        }
    }

    public void StartCapture(string? preferredMicrophoneName)
    {
        StopCapture();

        if (!IsInitialized)
            return;

        int deviceNumber = -1;
        if (!string.IsNullOrWhiteSpace(preferredMicrophoneName)
            && !preferredMicrophoneName.Equals("Predeterminado del sistema", StringComparison.OrdinalIgnoreCase))
        {
            var mics = GetAvailableMicrophones();
            var match = mics.FirstOrDefault(m =>
                string.Equals(m.Name, preferredMicrophoneName, StringComparison.OrdinalIgnoreCase)
                || m.Name.Contains(preferredMicrophoneName, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                deviceNumber = match.WaveInIndex;
        }

        try
        {
            // Independent bounded channels so Spanish Moonshine (~150ms) and English Vosk (~2ms) NEVER block each other!
            _spanishChannel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            });
            _englishChannel = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(64)
            {
                SingleReader = true,
                SingleWriter = false,
                FullMode = BoundedChannelFullMode.DropOldest
            });

            _workerCts = new CancellationTokenSource();
            _spanishWorkerTask = Task.Run(() => RunSpanishLoopAsync(_spanishChannel.Reader, _workerCts.Token));
            _englishWorkerTask = Task.Run(() => RunEnglishLoopAsync(_englishChannel.Reader, _workerCts.Token));

            _waveIn = new WaveIn
            {
                DeviceNumber = deviceNumber,
                WaveFormat = new WaveFormat(SampleRate, 16, 1),
                BufferMilliseconds = AudioBufferMs,
                NumberOfBuffers = 4
            };

            _waveIn.DataAvailable += OnWaveDataAvailable;
            _waveIn.RecordingStopped += OnRecordingStopped;
            _waveIn.StartRecording();
            IsRunning = true;
            _wasGateOpen = IsActivelyListening;
        }
        catch (Exception ex)
        {
            IsRunning = false;
            EngineError?.Invoke($"No se pudo abrir el micrófono: {ex.Message}");
        }
    }

    public void StopCapture()
    {
        IsRunning = false;

        if (_waveIn is not null)
        {
            try
            {
                _waveIn.DataAvailable -= OnWaveDataAvailable;
                _waveIn.RecordingStopped -= OnRecordingStopped;
                _waveIn.StopRecording();
            }
            catch
            {
                // Ignore disconnect race
            }
            finally
            {
                _waveIn.Dispose();
                _waveIn = null;
            }
        }

        _spanishChannel?.Writer.TryComplete();
        _englishChannel?.Writer.TryComplete();
        _workerCts?.Cancel();
        try
        {
            Task.WaitAll(
                new[] { _spanishWorkerTask, _englishWorkerTask }.Where(t => t is not null).Cast<Task>().ToArray(),
                300);
        }
        catch { /* ignore */ }

        _workerCts?.Dispose();
        _workerCts = null;
        _spanishWorkerTask = null;
        _englishWorkerTask = null;
        _spanishChannel = null;
        _englishChannel = null;

        AudioLevelChanged?.Invoke(0);
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is not null)
        {
            IsRunning = false;
            EngineError?.Invoke($"Micrófono desconectado o con error: {e.Exception.Message}");
        }
    }

    private void OnWaveDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0)
            return;

        double level = ComputeNormalizedPeak(e.Buffer, e.BytesRecorded);

        if (_isLearningMode)
        {
            AudioLevelChanged?.Invoke(level);
            lock (_learnLock)
            {
                if (_learnPcmBuffer is not null && _learnPcmBuffer.Count < LearnSampleMaxBytes)
                {
                    var slice = new byte[e.BytesRecorded];
                    Buffer.BlockCopy(e.Buffer, 0, slice, 0, e.BytesRecorded);
                    _learnPcmBuffer.AddRange(slice);

                    bool aboveGate = level >= Math.Max(_noiseGateThreshold, 0.04);
                    if (aboveGate)
                    {
                        _learnSpeechFrames++;
                        _learnSilenceFrames = 0;
                    }
                    else if (_learnSpeechFrames > 0)
                    {
                        _learnSilenceFrames++;
                    }
                }
            }
            return;
        }

        AudioLevelChanged?.Invoke(IsActivelyListening ? level : level * 0.25);

        if (!IsActivelyListening)
            return;

        // Absorb trailing syllables of a word that already triggered a hotkey so it never fires twice!
        if (ShouldSuppressPostTriggerTail(e.Buffer, e.BytesRecorded))
            return;

        var copy = new byte[e.BytesRecorded];
        Buffer.BlockCopy(e.Buffer, 0, copy, 0, e.BytesRecorded);

        if (_activeLanguage == CommandLanguage.Spanish)
        {
            if (_hasSpanishCommands)
                _spanishChannel?.Writer.TryWrite(copy);
        }
        else
        {
            if (_hasEnglishCommands)
                _englishChannel?.Writer.TryWrite(copy);
        }
    }

    private bool ShouldSuppressPostTriggerTail(byte[] pcm16Buffer, int bytesRecorded)
    {
        if (!_awaitingPostTriggerQuiet)
            return false;

        int samples = bytesRecorded / 2;
        _postTriggerElapsedSamples += samples;

        if (_postTriggerElapsedSamples >= PostTriggerTailMaxSamples)
        {
            _awaitingPostTriggerQuiet = false;
            _postTriggerElapsedSamples = 0;
            _postTriggerQuietSamples = 0;
            return false;
        }

        double rms = ComputeChunkRms(pcm16Buffer, bytesRecorded);
        double quietThreshold = Math.Clamp(_noiseFloorRms * 2.2 + 0.005, 0.005, 0.025);

        if (_postTriggerElapsedSamples >= PostTriggerTailMinSamples)
        {
            if (rms < quietThreshold)
            {
                _postTriggerQuietSamples += samples;
                if (_postTriggerQuietSamples >= QuietSamplesRequiredToReopen)
                {
                    _awaitingPostTriggerQuiet = false;
                    _postTriggerElapsedSamples = 0;
                    _postTriggerQuietSamples = 0;
                    return false;
                }
            }
            else
            {
                _postTriggerQuietSamples = 0;
            }
        }

        return true;
    }

    private static double ComputeChunkRms(byte[] pcm16Buffer, int bytesRecorded)
    {
        int sampleCount = bytesRecorded / 2;
        if (sampleCount <= 0)
            return 0.0;

        double sumSq = 0.0;
        for (int i = 0; i < sampleCount; i++)
        {
            float s = (short)(pcm16Buffer[i * 2] | (pcm16Buffer[i * 2 + 1] << 8)) / 32768.0f;
            sumSq += s * s;
        }
        return Math.Sqrt(sumSq / sampleCount);
    }

    private async Task RunSpanishLoopAsync(ChannelReader<byte[]> reader, CancellationToken ct)
    {
        try
        {
            await foreach (var chunk in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (!IsActivelyListening || _awaitingPostTriggerQuiet)
                    continue;

                lock (_spanishDecodeLock)
                {
                    ProcessSpanishRollingChunk(chunk, chunk.Length);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task RunEnglishLoopAsync(ChannelReader<byte[]> reader, CancellationToken ct)
    {
        try
        {
            await foreach (var chunk in reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (!IsActivelyListening || _awaitingPostTriggerQuiet)
                    continue;

                lock (_englishDecodeLock)
                {
                    if (_englishRecognizer is not null)
                        ProcessEnglishVoskChunk(_englishRecognizer, chunk, chunk.Length);
                }
            }
        }
        catch (OperationCanceledException) { }
    }

    // ==================== SPANISH MOONSHINE V2 LIVE ROLLING WINDOW + AGC ====================

    private void ProcessSpanishRollingChunk(byte[] pcm16Buffer, int bytesRecorded)
    {
        if (_spanishMoonshine is null)
            return;

        int sampleCount = bytesRecorded / 2;
        if (sampleCount <= 0)
            return;

        // Convert PCM16 to float and compute chunk RMS energy
        Span<float> chunk = sampleCount <= 2048 ? stackalloc float[sampleCount] : new float[sampleCount];
        double sumSq = 0.0;
        for (int i = 0; i < sampleCount; i++)
        {
            float s = (short)(pcm16Buffer[i * 2] | (pcm16Buffer[i * 2 + 1] << 8)) / 32768.0f;
            chunk[i] = s;
            sumSq += s * s;
        }
        double rms = Math.Sqrt(sumSq / sampleCount);
        double normalizedPeak = ComputeNormalizedPeak(pcm16Buffer, bytesRecorded);

        // Adaptive voice gate scaled by SpanishSensitivity + explicit visual NoiseGateThreshold
        double sensitivityFactor = 1.45 - _spanishSensitivity; // [1.35 at 0.10 .. 0.45 at 1.00], 0.75 at default 0.70
        double speechThreshold = Math.Clamp(_noiseFloorRms * (2.4 * sensitivityFactor) + 0.0035, 0.0035, 0.030);
        bool passesNoiseGate = _noiseGateThreshold <= 0.005 || normalizedPeak >= _noiseGateThreshold;
        bool isSpeechFrame = passesNoiseGate && rms >= speechThreshold;

        if (!isSpeechFrame && !_inSpeechSegment)
        {
            // Slowly adapt ambient noise floor during silence
            _noiseFloorRms = (_noiseFloorRms * 0.96) + (rms * 0.04);

            for (int i = 0; i < sampleCount; i++)
            {
                if (_preRollQueue.Count >= PreRollSamples)
                    _preRollQueue.Dequeue();
                _preRollQueue.Enqueue(chunk[i]);
            }
            return;
        }

        if (isSpeechFrame)
        {
            if (!_inSpeechSegment)
            {
                // Speech just started! Prepend 250ms pre-roll so initial plosives/trills ('regeneración', 'cólera') are intact
                _inSpeechSegment = true;
                if (_activeSpeechBuffer.Count == 0 && _preRollQueue.Count > 0)
                    _activeSpeechBuffer.AddRange(_preRollQueue);
            }

            _consecutiveSilenceSamples = 0;
            _flushedCurrentPause = false;
        }
        else
        {
            _consecutiveSilenceSamples += sampleCount;
        }

        // Append current chunk to rolling speech window
        for (int i = 0; i < sampleCount; i++)
            _activeSpeechBuffer.Add(chunk[i]);

        // Cap rolling window to 3.0s (sliding overlap) so continuous Discord chatter stays fast
        if (_activeSpeechBuffer.Count > MaxRollingSamples)
        {
            int removeCount = _activeSpeechBuffer.Count - KeepOverlapSamples;
            _activeSpeechBuffer.RemoveRange(0, removeCount);
        }

        _samplesSinceLastPartialDecode += sampleCount;

        // Trigger Case A: Live streaming step decode WHILE user is still speaking!
        if (TriggerOnPartialResults
            && isSpeechFrame
            && _activeSpeechBuffer.Count >= MinSpeechDecodeSamples
            && _samplesSinceLastPartialDecode >= StepDecodeSamples)
        {
            _samplesSinceLastPartialDecode = 0;
            DecodeCurrentSpanishBuffer(isPartial: true);
            return;
        }

        // Trigger Case B: User finished word/phrase (160ms trailing pause) -> immediate clean decode!
        if (!_flushedCurrentPause
            && _consecutiveSilenceSamples >= TrailingSilenceFlushSamples
            && _activeSpeechBuffer.Count >= 4000)
        {
            _flushedCurrentPause = true;
            _samplesSinceLastPartialDecode = 0;
            DecodeCurrentSpanishBuffer(isPartial: false);
        }

        // Full utterance reset after 450ms silence so next command starts on a clean slate
        if (_consecutiveSilenceSamples >= FullResetSilenceSamples)
        {
            ClearSpanishSpeechBuffer();
        }
    }

    private void DecodeCurrentSpanishBuffer(bool isPartial)
    {
        if (_spanishMoonshine is null || _activeSpeechBuffer.Count < 3200)
            return;

        // Copy & apply Automatic Gain Control (AGC) so even quiet / distant headset mics decode at peak accuracy!
        var audio = BuildNormalizedAudioWindow(_activeSpeechBuffer);

        string rawText;
        using (var stream = _spanishMoonshine.CreateStream())
        {
            stream.AcceptWaveform(SampleRate, audio);
            _spanishMoonshine.Decode(stream);
            rawText = stream.Result?.Text?.Trim() ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(rawText))
            return;

        var cleanTranscript = CleanTranscriptText(rawText);
        if (string.IsNullOrWhiteSpace(cleanTranscript))
            return;

        var displayTranscript = CollapseRepeatedPhrases(cleanTranscript);
        PartialTranscriptChanged?.Invoke(isPartial ? $"[ES] {displayTranscript}…" : $"[ES] {displayTranscript}");

        IReadOnlyList<VoiceCommandEntry> snapshot;
        lock (_configLock)
        {
            snapshot = _activeCommands;
        }

        // Match longer phrases first (e.g., "fuego lunar" before "fuego")
        VoiceCommandEntry? bestCmd = null;
        string? bestPhrase = null;
        int bestLen = -1;

        foreach (var cmd in snapshot)
        {
            if (!cmd.IsEnabled)
                continue;

            foreach (var phrase in cmd.GetSpanishPhraseList())
            {
                if (phrase.Length > bestLen
                    && MatchesCommandPhrase(cleanTranscript, phrase, enableLatinSpanishPhonetics: true, _spanishSensitivity))
                {
                    bestCmd = cmd;
                    bestPhrase = phrase;
                    bestLen = phrase.Length;
                }
            }
        }

        if (bestCmd is not null && bestPhrase is not null)
        {
            if (TryDispatchCommandHit(bestCmd, bestPhrase, "ES", isPartial))
            {
                ClearSpanishSpeechBuffer();
            }
        }
    }

    /// <summary>
    /// Boosts quiet microphone recordings to a healthy ~0.65 peak amplitude (up to 10x gain)
    /// and appends 100ms of clean tail silence so Moonshine's decoder finalizes the last syllable cleanly.
    /// </summary>
    public static float[] BuildNormalizedAudioWindow(List<float> buffer)
    {
        const int tailPad = 1600; // 100ms tail pad helps encoder-decoder finalize trailing syllables cleanly
        var arr = new float[buffer.Count + tailPad];
        buffer.CopyTo(arr, 0);

        float peak = 0f;
        for (int i = 0; i < buffer.Count; i++)
        {
            float abs = MathF.Abs(arr[i]);
            if (abs > peak)
                peak = abs;
        }

        if (peak > 0.008f && peak < 0.55f)
        {
            float gain = Math.Min(0.60f / peak, 6.0f);
            for (int i = 0; i < buffer.Count; i++)
                arr[i] = Math.Clamp(arr[i] * gain, -1.0f, 1.0f);
        }

        return arr;
    }

    private static string CollapseRepeatedPhrases(string cleanText)
    {
        var words = cleanText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length <= 1)
            return cleanText;

        var deduped = new List<string>(words.Length) { words[0] };
        for (int i = 1; i < words.Length; i++)
        {
            if (!string.Equals(words[i], words[i - 1], StringComparison.OrdinalIgnoreCase))
                deduped.Add(words[i]);
        }
        return string.Join(' ', deduped);
    }

    private void ClearSpanishSpeechBuffer()
    {
        _activeSpeechBuffer.Clear();
        _preRollQueue.Clear();
        _inSpeechSegment = false;
        _samplesSinceLastPartialDecode = 0;
        _consecutiveSilenceSamples = 0;
        _flushedCurrentPause = false;
    }

    // ==================== ENGLISH VOSK STREAM ====================

    private void ProcessEnglishVoskChunk(VoskRecognizer recognizer, byte[] buffer, int bytesRecorded)
    {
        double normalizedPeak = ComputeNormalizedPeak(buffer, bytesRecorded);
        bool passesNoiseGate = _noiseGateThreshold <= 0.005 || normalizedPeak >= _noiseGateThreshold;

        byte[] fedBuffer;
        if (passesNoiseGate)
        {
            _englishGateHoldFrames = 18; // Keep ~540ms trailing window open so Vosk finalizes cleanly
            fedBuffer = buffer;
        }
        else if (_englishGateHoldFrames > 0)
        {
            _englishGateHoldFrames--;
            fedBuffer = new byte[bytesRecorded]; // Feed clean silence to flush Result()
        }
        else
        {
            return;
        }

        bool isFinal = recognizer.AcceptWaveform(fedBuffer, bytesRecorded);
        if (isFinal)
        {
            _lastEnglishPartial = string.Empty;
            _englishPartialStabilityCount = 0;

            var clean = CleanTranscriptText(ExtractJsonStringField(recognizer.Result(), "text"));
            if (!string.IsNullOrWhiteSpace(clean))
            {
                PartialTranscriptChanged?.Invoke($"[EN] {clean}");
                TryMatchEnglishTranscript(clean, isPartial: false);
            }
        }
        else if (TriggerOnPartialResults)
        {
            // Since English now runs exclusively when checked, fire immediately on the very 1st partial match (<60ms zero lag!)
            var cleanPartial = CleanTranscriptText(ExtractJsonStringField(recognizer.PartialResult(), "partial"));
            if (!string.IsNullOrWhiteSpace(cleanPartial))
            {
                PartialTranscriptChanged?.Invoke($"[EN] {cleanPartial}…");
                TryMatchEnglishTranscript(cleanPartial, isPartial: true);
            }
        }
    }

    private static bool MeetsEnglishConfidence(string voskResultJson, double minConfidence)
    {
        try
        {
            using var doc = JsonDocument.Parse(voskResultJson);
            if (!doc.RootElement.TryGetProperty("result", out var arr) || arr.ValueKind != JsonValueKind.Array)
                return true;

            double sum = 0.0;
            int count = 0;
            foreach (var item in arr.EnumerateArray())
            {
                if (item.TryGetProperty("word", out var w) && w.GetString() == "[unk]")
                    continue;
                if (item.TryGetProperty("conf", out var confProp) && confProp.TryGetDouble(out double c))
                {
                    sum += c;
                    count++;
                }
            }

            return count == 0 || (sum / count) >= minConfidence;
        }
        catch
        {
            return true;
        }
    }

    private void TryMatchEnglishTranscript(string transcript, bool isPartial)
    {
        var cleanTranscript = CleanTranscriptText(transcript);
        if (string.IsNullOrWhiteSpace(cleanTranscript))
            return;

        IReadOnlyList<VoiceCommandEntry> snapshot;
        lock (_configLock)
        {
            snapshot = _activeCommands;
        }

        foreach (var cmd in snapshot)
        {
            if (!cmd.IsEnabled)
                continue;

            foreach (var phrase in cmd.GetEnglishPhraseList())
            {
                if (ContainsWholePhrase(cleanTranscript, phrase))
                {
                    if (TryDispatchCommandHit(cmd, phrase, "EN", isPartial))
                    {
                        _englishRecognizer?.Reset();
                        return;
                    }
                }
            }
        }
    }

    private bool TryDispatchCommandHit(VoiceCommandEntry cmd, string matchedPhrase, string langBadge, bool isPartial)
    {
        long now = Environment.TickCount64;

        // Global cross-engine lockout prevents ES + EN or queued partial+final chunks from double-firing on one utterance
        long prevAny = Interlocked.Read(ref _lastAnyTriggerTick);
        if (prevAny > 0 && (now - prevAny) < MinCrossEngineLockoutMs)
            return false;

        if (_lastTriggeredTicks.TryGetValue(cmd.Id, out long lastTick)
            && (now - lastTick) < Math.Max(cmd.CooldownMs, 350))
        {
            return false;
        }

        Interlocked.Exchange(ref _lastAnyTriggerTick, now);
        _lastTriggeredTicks[cmd.Id] = now;
        _postTriggerElapsedSamples = 0;
        _postTriggerQuietSamples = 0;
        _awaitingPostTriggerQuiet = true;

        // Drain any stale pre-trigger audio chunks sitting in both channels and reset state cleanly!
        DrainChannelReader(_spanishChannel?.Reader);
        DrainChannelReader(_englishChannel?.Reader);

        if (langBadge == "EN")
        {
            // Also clear Spanish rolling buffer on an English hit (lock-free safe via flag + try-enter)
            if (Monitor.TryEnter(_spanishDecodeLock))
            {
                try { ClearSpanishSpeechBuffer(); }
                finally { Monitor.Exit(_spanishDecodeLock); }
            }
        }
        else
        {
            if (Monitor.TryEnter(_englishDecodeLock))
            {
                try
                {
                    _englishRecognizer?.Reset();
                    _lastEnglishPartial = string.Empty;
                    _englishPartialStabilityCount = 0;
                }
                finally { Monitor.Exit(_englishDecodeLock); }
            }
        }

        CommandDetected?.Invoke(new VoiceDetectionEvent(cmd, matchedPhrase, langBadge, isPartial));
        return true;
    }

    private static void DrainChannelReader(ChannelReader<byte[]>? reader)
    {
        if (reader is null)
            return;

        while (reader.TryRead(out _)) { }
    }

    // ==================== LATIN AMERICAN SPANISH WORD & PHONETIC MATCHER ====================

    public static bool MatchesCommandPhrase(
        string cleanTranscript,
        string targetPhrase,
        bool enableLatinSpanishPhonetics,
        double sensitivity = 0.70)
    {
        if (string.IsNullOrWhiteSpace(cleanTranscript) || string.IsNullOrWhiteSpace(targetPhrase))
            return false;

        // 1. Exact or diacritic-free whole-phrase match ('Regeneración' == 'regeneracion', 'Cólera' == 'colera')
        if (ContainsWholePhrase(cleanTranscript, targetPhrase))
            return true;

        var tNoAcc = VoiceCommandEntry.RemoveDiacritics(cleanTranscript);
        var pNoAcc = VoiceCommandEntry.RemoveDiacritics(targetPhrase);
        if (ContainsWholePhrase(tNoAcc, pNoAcc))
            return true;

        if (!enableLatinSpanishPhonetics)
            return false;

        // 2. Canonical Latin American phonetic whole-phrase match (seseo c/z->s, yeísmo ll->y, v->b, silent h)
        var tPhon = VoiceCommandEntry.ToLatinSpanishPhoneticKey(cleanTranscript);
        var pPhon = VoiceCommandEntry.ToLatinSpanishPhoneticKey(targetPhrase);
        if (pPhon.Length >= 3 && ContainsWholePhrase(tPhon, pPhon))
            return true;

        // 3. Word-window Latin American allophone & relaxed ending comparison
        var tWords = tPhon.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var pWords = pPhon.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tWords.Length < pWords.Length || pWords.Length == 0)
            return false;

        var pRelaxed = RelaxSpanishWords(pWords);
        double maxArticulatory = 0.20 + (sensitivity * 0.68) + (pPhon.Length >= 8 ? 0.35 : 0.0);

        for (int start = 0; start <= tWords.Length - pWords.Length; start++)
        {
            var slice = tWords.AsSpan(start, pWords.Length);
            var winRelaxed = RelaxSpanishWords(slice);
            if (pRelaxed.Length >= 4 && string.Equals(winRelaxed, pRelaxed, StringComparison.Ordinal))
                return true;

            // Articulatory phonetic similarity on 5+ char phrases (handles 'juego lunar', 'koleda', 'regenerasion', etc.)
            var winJoined = VoiceCommandEntry.SpanishTextToCanonicalPhonemes(string.Join(' ', slice.ToArray()));
            var targetJoined = VoiceCommandEntry.SpanishTextToCanonicalPhonemes(targetPhrase);
            if (targetJoined.Length >= 5 && ComputeArticulatoryDistance(winJoined, targetJoined) <= maxArticulatory)
                return true;
        }

        return false;
    }

    private static string RelaxSpanishWords(ReadOnlySpan<string> phoneticWords)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < phoneticWords.Length; i++)
        {
            if (i > 0) sb.Append(' ');
            var w = StripAspiratedSpanishS(phoneticWords[i]);
            if (w.Length >= 5 && (w[^1] == 'r' || w[^1] == 'd'))
                w = w[..^1];
            sb.Append(w);
        }
        return sb.ToString();
    }

    public static string StripAspiratedSpanishS(string phonetic)
    {
        if (string.IsNullOrEmpty(phonetic))
            return string.Empty;

        var sb = new StringBuilder(phonetic.Length);
        for (int i = 0; i < phonetic.Length; i++)
        {
            char c = phonetic[i];
            if (c == 's')
            {
                bool isEnd = i == phonetic.Length - 1 || phonetic[i + 1] == ' ';
                bool beforeConsonant = i + 1 < phonetic.Length && phonetic[i + 1] is not ('a' or 'e' or 'i' or 'o' or 'u' or ' ');
                if (isEnd || beforeConsonant)
                    continue;
            }
            sb.Append(c);
        }
        return sb.ToString();
    }

    public static double ComputeArticulatoryDistance(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
    {
        int n = a.Length;
        int m = b.Length;
        if (n == 0) return m;
        if (m == 0) return n;

        Span<double> prev = stackalloc double[m + 1];
        Span<double> curr = stackalloc double[m + 1];

        for (int j = 0; j <= m; j++)
            prev[j] = j * 0.75;

        for (int i = 1; i <= n; i++)
        {
            curr[0] = i * 0.75;
            for (int j = 1; j <= m; j++)
            {
                double subCost = PhonemeSubstitutionCost(a[i - 1], b[j - 1]);
                double delCost = a[i - 1] is 'g' or 'd' or 'b' or 's' ? 0.40 : 0.75;
                double insCost = b[j - 1] is 'g' or 'd' or 'b' or 's' ? 0.40 : 0.75;

                curr[j] = Math.Min(
                    Math.Min(curr[j - 1] + insCost, prev[j] + delCost),
                    prev[j - 1] + subCost);
            }
            curr.CopyTo(prev);
        }

        return prev[m];
    }

    private static double PhonemeSubstitutionCost(char p1, char p2)
    {
        if (p1 == p2) return 0.0;
        char lo = p1 < p2 ? p1 : p2;
        char hi = p1 < p2 ? p2 : p1;

        return (lo, hi) switch
        {
            ('g', 'k') or ('b', 'p') or ('d', 't') => 0.30,
            ('b', 'g') => 0.30,
            ('f', 'x') => 0.32,
            ('d', 'r') => 0.30,
            ('l', 'r') => 0.78,
            ('e', 'i') or ('o', 'u') or ('i', 'y') => 0.28,
            ('m', 'n') => 0.30,
            _ => 1.00
        };
    }

    private void RebuildRecognizersLocked()
    {
        _hasSpanishCommands = _activeCommands.Any(c => c.IsEnabled && c.GetSpanishPhraseList().Count > 0);

        lock (_spanishDecodeLock)
        {
            ClearSpanishSpeechBuffer();
        }

        lock (_englishDecodeLock)
        {
            if (_englishModel is not null)
            {
                var enPhrases = BuildGrammarPhrases(CommandLanguage.English);
                _hasEnglishCommands = enPhrases.Count > 1;

                _englishRecognizer?.Dispose();
                _englishRecognizer = CreateGrammarRecognizerSafe(_englishModel, enPhrases);
            }
        }
    }

    public List<string> BuildGrammarPhrases(CommandLanguage targetLanguage)
    {
        var phrases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var cmd in _activeCommands)
        {
            if (!cmd.IsEnabled)
                continue;

            var sourceList = targetLanguage == CommandLanguage.Spanish
                ? cmd.GetSpanishPhraseList()
                : cmd.GetEnglishPhraseList();

            foreach (var rawPhrase in sourceList)
            {
                if (targetLanguage == CommandLanguage.English && _englishModel is not null)
                {
                    var words = rawPhrase.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    bool allInEnglishVocab = words.Length > 0 && words.All(w => _englishModel.FindWord(w) >= 0);
                    if (!allInEnglishVocab)
                        continue;
                }

                phrases.Add(rawPhrase);
            }
        }

        var result = phrases.OrderBy(p => p, StringComparer.Ordinal).ToList();
        result.Add("[unk]");
        return result;
    }

    public static bool ContainsWholePhrase(string transcript, string targetPhrase)
    {
        if (string.IsNullOrWhiteSpace(transcript) || string.IsNullOrWhiteSpace(targetPhrase))
            return false;

        if (string.Equals(transcript, targetPhrase, StringComparison.OrdinalIgnoreCase))
            return true;

        int idx = transcript.IndexOf(targetPhrase, StringComparison.OrdinalIgnoreCase);
        while (idx >= 0)
        {
            bool startOk = idx == 0 || transcript[idx - 1] == ' ';
            int endPos = idx + targetPhrase.Length;
            bool endOk = endPos == transcript.Length || transcript[endPos] == ' ';
            if (startOk && endOk)
                return true;

            idx = transcript.IndexOf(targetPhrase, idx + 1, StringComparison.OrdinalIgnoreCase);
        }

        return false;
    }

    public static string CleanTranscriptText(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return string.Empty;

        var sb = new StringBuilder(raw.Length);
        foreach (var ch in raw.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch) || ch == '\'' || char.IsWhiteSpace(ch))
                sb.Append(ch);
            else
                sb.Append(' ');
        }

        var tokens = sb.ToString()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => !t.Equals("[unk]", StringComparison.OrdinalIgnoreCase)
                        && !t.Equals("unk", StringComparison.OrdinalIgnoreCase));

        return string.Join(' ', tokens);
    }

    private static VoskRecognizer CreateGrammarRecognizerSafe(Model model, List<string> phrases)
    {
        VoskRecognizer rec;
        try
        {
            var grammarJson = JsonSerializer.Serialize(phrases);
            rec = new VoskRecognizer(model, SampleRate, grammarJson);
        }
        catch
        {
            rec = new VoskRecognizer(model, SampleRate);
        }
        rec.SetWords(true);
        return rec;
    }

    private void UpdateGateTransition()
    {
        bool nowOpen = IsActivelyListening;
        if (_wasGateOpen && !nowOpen)
        {
            lock (_spanishDecodeLock)
            {
                ClearSpanishSpeechBuffer();
            }
            lock (_englishDecodeLock)
            {
                _englishRecognizer?.Reset();
            }
        }
        _wasGateOpen = nowOpen;
    }

    private static string ExtractJsonStringField(string json, string fieldName)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty(fieldName, out var prop) && prop.ValueKind == JsonValueKind.String)
                return prop.GetString() ?? string.Empty;
        }
        catch
        {
            // Ignore malformed JSON
        }
        return string.Empty;
    }

    private static double ComputeNormalizedPeak(byte[] pcm16Buffer, int bytesRecorded)
    {
        short maxSample = 0;
        for (int i = 0; i + 1 < bytesRecorded; i += 2)
        {
            short sample = (short)(pcm16Buffer[i] | (pcm16Buffer[i + 1] << 8));
            short abs = sample == short.MinValue ? short.MaxValue : Math.Abs(sample);
            if (abs > maxSample)
                maxSample = abs;
        }
        double linear = maxSample / 32768.0;
        return Math.Clamp(Math.Sqrt(linear * 2.2), 0.0, 1.0);
    }

    private void DisposeRecognizersLocked()
    {
        _spanishMoonshine?.Dispose();
        _englishRecognizer?.Dispose();
        _englishModel?.Dispose();

        _spanishMoonshine = null;
        _englishRecognizer = null;
        _englishModel = null;
    }

    public void Dispose()
    {
        StopCapture();
        lock (_configLock)
        {
            DisposeRecognizersLocked();
        }
    }
}
