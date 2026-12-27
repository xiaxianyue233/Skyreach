using System.Diagnostics;
using Skyreach.Core.Diagnostics;
using Skyreach.Core.Platform;
using SherpaOnnx;

namespace Skyreach.Core.Voice;

/// <summary>Turns 16 kHz mono samples into text with a downloaded sherpa-onnx model; one recognizer per model, kept loaded.
/// Decoding runs side by side, so captioning an old recording never holds up dictation.</summary>
public sealed class LocalSpeechRecognizer : IDisposable
{
    private readonly LeasedCache<OfflineRecognizer> _recognizers = new();
    private readonly Lock _configGate = new();
    private readonly Dictionary<string, string> _loadedSignatures = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<SpeechHotwords.ReplacementRule>> _replacements = new(StringComparer.Ordinal);

    /// <summary>Tests read an installed model without using the user's settings folder.</summary>
    internal string? ModelFolder { get; init; }
    /// <summary>Use modified_beam_search (with optional hotwords) for transducer models.</summary>
    public bool UseBeamSearch { get; set; } = true;
    /// <summary>Path to the user-editable hotwords file; null disables hotwords.</summary>
    public string? HotwordsFile { get; set; }
    public float HotwordsScore { get; set; } = SpeechHotwords.DefaultScore;
    public int MaxActivePaths { get; set; } = SpeechHotwords.DefaultMaxActivePaths;

    /// <summary>Load a model ahead of time, so the first dictation does not wait for it.</summary>
    public void Preload(string modelKey)
    {
        var model = SpeechModels.Get(modelKey);
        if (!SpeechModels.IsInstalled(model)) return;
        try
        {
            InvalidateIfChanged(model);
            _recognizers.Use(model.Key, () => Load(model), _ => true);
        }
        catch (Exception error) { Log.Error("Could not load the speech recognition model", error); }
    }

    /// <summary>Release the recognizer before its model is deleted or downloaded again. A decode in progress finishes first.</summary>
    public void Unload(string modelKey)
    {
        lock (_configGate)
        {
            _loadedSignatures.Remove(modelKey);
            _replacements.Remove(modelKey);
        }
        _recognizers.Remove(modelKey);
    }

    public string Transcribe(string modelKey, float[] samples)
    {
        var model = SpeechModels.Get(modelKey);
        InvalidateIfChanged(model);
        var raw = _recognizers.Use(model.Key, () => Load(model), recognizer =>
            SpeechText.JoinSpelledLetters(SpeechParts.Transcribe(samples, part =>
            {
                using var stream = recognizer.CreateStream();
                stream.AcceptWaveform(16_000, part);
                recognizer.Decode(stream);
                return stream.Result.Text;
            })));
        List<SpeechHotwords.ReplacementRule>? rules;
        lock (_configGate) _replacements.TryGetValue(model.Key, out rules);
        return rules is { Count: > 0 } ? SpeechHotwords.ApplyReplacements(raw, rules) : raw;
    }

    private static bool SupportsBeamHotwords(SpeechModelKind kind) =>
        kind is SpeechModelKind.ZipformerTransducer or SpeechModelKind.NemoTransducer;

    private string SignatureFor(SpeechModel model)
    {
        if (!SupportsBeamHotwords(model.Kind) || !UseBeamSearch) return "greedy";
        var hotwords = HotwordsFile;
        if (string.IsNullOrWhiteSpace(hotwords) || !File.Exists(hotwords))
            return $"beam:{MaxActivePaths}:none";
        var info = new FileInfo(hotwords);
        return $"beam:{MaxActivePaths}:{HotwordsScore:0.##}:{hotwords}:{info.LastWriteTimeUtc.Ticks}:{info.Length}";
    }

    private void InvalidateIfChanged(SpeechModel model)
    {
        var sig = SignatureFor(model);
        bool changed;
        lock (_configGate)
        {
            changed = _loadedSignatures.TryGetValue(model.Key, out var previous) && previous != sig;
            if (changed)
            {
                _loadedSignatures.Remove(model.Key);
                _replacements.Remove(model.Key);
            }
        }
        if (changed) _recognizers.Remove(model.Key);
    }

    private OfflineRecognizer Load(SpeechModel model)
    {
        if (ModelFolder == null && !SpeechModels.IsInstalled(model))
            throw new FileNotFoundException($"The speech model {model.Label} has not been downloaded");
        var started = Stopwatch.StartNew();
        var folder = ModelFolder ?? SpeechModels.Directory(model);
        var signature = SignatureFor(model);
        var tokensPath = Path.Combine(folder, model.ModelFile("tokens.txt"));
        var useBeam = SupportsBeamHotwords(model.Kind) && UseBeamSearch;
        string? compiledHotwords = null;
        var hotwordCount = 0;
        var rules = new List<SpeechHotwords.ReplacementRule>();

        if (useBeam && !string.IsNullOrWhiteSpace(HotwordsFile) && File.Exists(HotwordsFile))
        {
            try
            {
                // Place the compiled file next to tokens.txt so sherpa-onnx's narrow C++ file reader
                // uses the same validated directory as the model itself (avoids non-ASCII %TEMP% paths).
                var compiledPath = Path.Combine(folder, ".hotwords.compiled.txt");
                (compiledHotwords, hotwordCount, rules) = SpeechHotwords.Compile(HotwordsFile, tokensPath, compiledPath);
            }
            catch (Exception error)
            {
                Log.Warning($"Could not compile hotwords file {HotwordsFile}: {error.Message}");
            }
        }

        OfflineRecognizer Create(bool beam, string? hotwordsPath)
        {
            string FilePath(string prefix) => Path.Combine(folder, model.ModelFile(prefix));
            var config = new OfflineRecognizerConfig();
            config.FeatConfig.SampleRate = 16_000;
            config.FeatConfig.FeatureDim = 80;
            config.ModelConfig.Tokens = tokensPath;
            config.ModelConfig.NumThreads = Math.Clamp(Environment.ProcessorCount, 1, 4);
            config.ModelConfig.Provider = "cpu";
            config.ModelConfig.Debug = 0;
            switch (model.Kind)
            {
                case SpeechModelKind.Paraformer:
                    config.ModelConfig.Paraformer.Model = FilePath("model.");
                    break;
                case SpeechModelKind.NemoCtc:
                    config.ModelConfig.NeMoCtc.Model = FilePath("model.");
                    break;
                case SpeechModelKind.ZipformerTransducer:
                case SpeechModelKind.NemoTransducer:
                    config.ModelConfig.Transducer.Encoder = FilePath("encoder");
                    config.ModelConfig.Transducer.Decoder = FilePath("decoder");
                    config.ModelConfig.Transducer.Joiner = FilePath("joiner");
                    if (model.Kind == SpeechModelKind.NemoTransducer) config.ModelConfig.ModelType = "nemo_transducer";
                    break;
            }
            if (beam)
            {
                config.DecodingMethod = "modified_beam_search";
                config.MaxActivePaths = Math.Clamp(MaxActivePaths, 2, 16);
                if (!string.IsNullOrEmpty(hotwordsPath))
                {
                    config.HotwordsFile = hotwordsPath;
                    config.HotwordsScore = HotwordsScore;
                }
            }
            else
            {
                config.DecodingMethod = "greedy_search";
            }
            return new OfflineRecognizer(config);
        }

        OfflineRecognizer recognizer;
        var mode = useBeam ? (compiledHotwords != null ? $"modified_beam_search+{hotwordCount}hw+{rules.Count}rules" : "modified_beam_search") : "greedy_search";
        try
        {
            recognizer = Create(useBeam, compiledHotwords);
            // sherpa-onnx C-API can return an invalid native handle without throwing if config validation fails.
            using var probe = recognizer.CreateStream();
            if (probe == null || probe.Handle == IntPtr.Zero)
            {
                recognizer.Dispose();
                throw new InvalidOperationException("sherpa-onnx returned an invalid recognizer handle");
            }
        }
        catch (Exception error) when (useBeam)
        {
            Log.Warning($"Beam search / hotwords init failed for {model.Key}, falling back to greedy_search: {error.Message}");
            recognizer = Create(false, null);
            mode = "greedy_search(fallback)";
        }

        lock (_configGate)
        {
            _loadedSignatures[model.Key] = signature;
            _replacements[model.Key] = rules;
        }
        Log.Info($"Loaded speech model {model.Key} ({mode}) in {started.ElapsedMilliseconds} ms");
        return recognizer;
    }

    public void Dispose() => _recognizers.Dispose();
}

public sealed record DictationResult(bool Success, string Message, string Text = "", byte[]? OggOpus = null);

/// <summary>Capture locally and use the input mode selected at the start of each recording.</summary>
public sealed class LocalDictation
{
    /// <summary>A little audio after the key is released, so the last word is not cut off.</summary>
    private static readonly TimeSpan ReleaseTail = TimeSpan.FromMilliseconds(250);

    private readonly IMicrophone _microphone;
    private readonly LocalSpeechRecognizer _recognizer;
    private readonly Lock _gate = new();
    private (IMicrophoneRecording Recording, string? Model)? _active;
    private int _session;

    public LocalDictation(IMicrophone microphone, LocalSpeechRecognizer recognizer)
    {
        _microphone = microphone;
        _recognizer = recognizer;
    }

    /// <summary>How loud the recording is right now, in dB, or NaN while nothing is recorded.</summary>
    public double Level { get { lock (_gate) return _active?.Recording.Level ?? double.NaN; } }

    public bool IsRecording { get { lock (_gate) return _active != null; } }

    public event Action<bool, string>? Started;            // success, message
    public event Action<DictationResult>? Finished;

    public IReadOnlyList<string> InputDevices()
    {
        try { return _microphone.InputDevices(); }
        catch (Exception error) { Log.Error("Could not list microphones", error); return []; }
    }

    public void Preload(string modelKey) =>
        Task.Run(() => _recognizer.Preload(modelKey));

    public void Unload(string modelKey) => _recognizer.Unload(modelKey);

    /// <param name="modelKey">Local model key, or null for direct Codex audio.</param>
    public void Start(string? modelKey, string deviceName)
    {
        int session;
        lock (_gate) session = ++_session;
        Task.Run(() =>
        {
            try
            {
                if (modelKey != null && !SpeechModels.IsInstalled(SpeechModels.Get(modelKey)))
                    throw new FileNotFoundException("Download the speech model in Settings, Recording first");
                var recording = _microphone.Start(deviceName);
                lock (_gate)
                {
                    if (session != _session) { recording.Dispose(); return; }
                    _active = (recording, modelKey);
                    Log.Info($"Microphone ready mode={modelKey ?? "codex"} device={recording.DeviceName}");
                    Started?.Invoke(true, "The microphone is listening");
                }
            }
            catch (Exception error)
            {
                lock (_gate)
                {
                    if (session != _session) return;
                    Log.Error("Could not start the microphone", error);
                    Started?.Invoke(false, error is FileNotFoundException ? error.Message : $"Could not start the microphone: {error.Message}");
                }
            }
        });
    }

    public void Stop(bool cancel)
    {
        (IMicrophoneRecording Recording, string? Model)? active;
        lock (_gate)
        {
            _session++;
            active = _active;
            _active = null;
        }
        var cancelled = new DictationResult(true, "Dictation cancelled");
        if (active is not { } capture)
        {
            if (cancel) Finished?.Invoke(cancelled);
            return;
        }
        Task.Run(async () =>
        {
            try
            {
                float[] samples;
                using (capture.Recording)
                {
                    if (!cancel) await Task.Delay(ReleaseTail);
                    samples = capture.Recording.Stop();
                }
                if (cancel) { Finished?.Invoke(cancelled); return; }
                if (samples.Length == 0) { Finished?.Invoke(new(false, "The microphone captured no audio")); return; }
                if (capture.Model == null)
                {
                    var audio = VoiceMessage.Encode(samples);
                    Finished?.Invoke(audio == null ? new(false, "The microphone was silent")
                        : new(true, "Voice message", OggOpus: audio));
                    return;
                }
                var started = Stopwatch.StartNew();
                var text = _recognizer.Transcribe(capture.Model, samples);
                Log.Info($"Local dictation finished model={capture.Model} chars={text.Length} " +
                         $"duration_s={samples.Length / 16_000.0:F1} latency_ms={started.ElapsedMilliseconds}");
                Finished?.Invoke(new(true, "Recognized", text));
            }
            catch (Exception error)
            {
                Log.Error("Voice input failed", error);
                Finished?.Invoke(new(false, $"Speech recognition failed: {error.Message}"));
            }
        });
    }
}
