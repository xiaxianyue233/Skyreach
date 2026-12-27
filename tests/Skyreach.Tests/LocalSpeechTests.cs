using Skyreach.Core.Chat;
using Concentus;
using Concentus.Oggfile;
using Skyreach.Core.Platform;
using Skyreach.Core.Configuration;
using Skyreach.Core.Voice;

namespace Skyreach.Tests;

public class LocalSpeechTests
{
    private static readonly string Cache = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", ".cache"));

    [Fact]
    public void TwoWaitingRecordingsBecomeOne()
    {
        static byte[] Tone(int seconds) => VoiceMessage.Encode(Enumerable.Range(0, seconds * 16_000).Select(n => 0.25f * MathF.Sin(0.15f * n)).ToArray())!;
        var both = VoiceCaption.Join(Tone(1), Tone(2))!;
        Assert.InRange(new VoiceCaption(both, "").Decode(CancellationToken.None).Length / 16_000d, 3.3, 3.8);
        Assert.Null(VoiceCaption.Join(Tone(1), [1, 2, 3]));
    }

    [Fact]
    public void DirectAudioIsDefaultAndSherpaChoiceSurvivesReload()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, "{}");
            var store = new SettingsStore(path);
            Assert.Equal("codex", store.Settings.SttBackend);
            store.Settings.SttBackend = "sherpa";
            store.SaveNow();
            Assert.Equal("sherpa", new SettingsStore(path).Settings.SttBackend);
        }
        finally { File.Delete(path); }
    }

    private sealed class Microphone(float[] samples) : IMicrophone, IMicrophoneRecording
    {
        public string DeviceName => "Synthetic";
        public float Peak => 0.5f;
        public bool Disposed { get; private set; }
        public IReadOnlyList<string> InputDevices() => [DeviceName];
        public IMicrophoneRecording Start(string deviceName) => this;
        public float[] Stop() => samples;
        public void Dispose() => Disposed = true;
    }

    private static async Task<DictationResult> RecordAsync(float[] samples, bool cancel = false, string? model = null)
    {
        var microphone = new Microphone(samples);
        using var recognizer = new LocalSpeechRecognizer();
        var input = new LocalDictation(microphone, recognizer);
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = new TaskCompletionSource<DictationResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        input.Started += (ok, _) => started.SetResult(ok);
        input.Finished += result => finished.SetResult(result);
        input.Start(model, microphone.DeviceName);
        Assert.True(await started.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        input.Stop(cancel);
        var result = await finished.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(microphone.Disposed);
        return result;
    }

    [Fact]
    public async Task DirectVoiceEncodesPlayableOggOpusAndTrimsOnlyQuietEdges()
    {
        var samples = new float[64_000];
        for (var i = 16_000; i < 48_000; i++)
            if (i < 28_000 || i >= 36_000) samples[i] = 0.5f * MathF.Sin(i * 0.12f);
        var result = await RecordAsync(samples);
        Assert.True(result.Success, result.Message);
        Assert.Empty(result.Text);
        var bytes = Assert.IsType<byte[]>(result.OggOpus);
        Assert.True(bytes.AsSpan().StartsWith("OggS"u8));
        Assert.True(bytes.AsSpan().IndexOf("OpusHead"u8) > 0);
        Assert.InRange(bytes.Length, 500, 20_000);
        using var decoder = OpusCodecFactory.CreateDecoder(16_000, 1);
        var stream = new OpusOggReadStream(decoder, new MemoryStream(bytes));
        var decoded = new List<short>();
        while (stream.HasNextPacket && stream.DecodeNextPacket() is { } packet) decoded.AddRange(packet);
        Assert.True(string.IsNullOrEmpty(stream.LastError), stream.LastError);
        stream.Close();
        Assert.InRange(decoded.Count, 36_000, 38_000);
        Assert.Contains(decoded.Take(10_000), s => s > 1000);
        Assert.Contains(decoded.TakeLast(10_000), s => s > 1000);
    }

    [Fact]
    public void HistoryCanCaptionEmbeddedOpusWithoutExposingTheRecording()
    {
        var samples = Enumerable.Range(0, 16_000).Select(i => 0.5f * MathF.Sin(i * 0.12f)).ToArray();
        var audio = Assert.IsType<byte[]>(VoiceMessage.Encode(samples));
        var url = "data:audio/ogg;base64," + Convert.ToBase64String(audio);
        var turn = System.Text.Json.JsonSerializer.SerializeToElement(new
        {
            items = new[] { new { type = "userMessage", content = new object[]
                { new { type = "audio", url }, new { type = "text", text = "typed" } } } }
        });
        var message = Assert.Single(CodexThreads.History([turn]));
        Assert.Equal(ChatRequest.VoicePrompt("typed"), message.Text);
        Assert.DoesNotContain("PendingCaption", System.Text.Json.JsonSerializer.Serialize(message));
        var caption = Assert.IsType<VoiceCaption>(message.PendingCaption);
        var decoded = caption.Decode(default);
        Assert.InRange(decoded.Length, 15_680, 16_640);
        Assert.Contains(decoded, sample => sample > 0.1f);
        Assert.Empty(caption.Decode(new CancellationToken(canceled: true)));
    }

    [Theory]
    [InlineData("https://example.invalid/audio.ogg")]
    [InlineData("file:///sample.ogg")]
    [InlineData("data:audio/ogg;base64,!?")]
    [InlineData("data:audio/ogg;base64,AQID")]
    public void HistoryRejectsExternalOrInvalidAudio(string url) =>
        Assert.Null(VoiceCaption.FromHistory(url, ""));

    [Fact]
    public async Task SilenceAndCancellationProduceNoAttachment()
    {
        var silence = await RecordAsync(new float[16_000]);
        Assert.False(silence.Success);
        Assert.Null(silence.OggOpus);
        var cancelled = await RecordAsync([0.5f, 0.4f], cancel: true);
        Assert.Null(cancelled.OggOpus);
        Assert.Empty(cancelled.Text);
    }

    [SkippableFact]
    public async Task SherpaModeProducesTextOnly()
    {
        var sample = Path.Combine(Cache, "speech-samples", "en.wav");
        SpeechModels.Root = Path.Combine(Cache, "models");
        Skip.If(!File.Exists(sample) || !SpeechModels.IsInstalled(SpeechModels.Get(SpeechModels.XAsr)));
        var result = await RecordAsync(ReadWav(sample), model: SpeechModels.XAsr);
        Assert.True(result.Success, result.Message);
        Assert.NotEmpty(result.Text);
        Assert.Null(result.OggOpus);
    }

    [Fact]
    public void EveryModelListsCheckedFilesAndAHuggingFaceRepo()
    {
        foreach (var model in SpeechModels.All)
        {
            Assert.False(string.IsNullOrEmpty(model.HuggingFaceRepo));
            Assert.Contains(model.Files, f => f.Name == "tokens.txt");
            Assert.All(model.Files, f => Assert.Matches("^[0-9a-f]{64}$", f.Sha256));
            Assert.All(model.Files, f => Assert.True(f.Size > 0));
        }
        Assert.Equal(SpeechModels.All.Count, SpeechModels.All.Select(m => m.Key).Distinct().Count());
    }

    [Fact]
    public void TheSpeechDetectorComesOnlyFromItsRelease()
    {
        Assert.Equal("https://github.com/k2-fsa/sherpa-onnx/releases/download/asr-models/silero_vad.onnx",
            SpeechModelSource.Url(SpeechModelSource.GitHub, SpeechModels.Silero, "silero_vad.onnx"));
        foreach (var source in SpeechModelSource.Order(SpeechModelSource.ModelScope))
        {
            Assert.Null(SpeechModelSource.Url(source, SpeechModels.Silero, "silero_vad.onnx"));
            Assert.NotEqual(SpeechModelSource.GitHub, source);
        }
        Assert.Null(SpeechModelSource.Url(SpeechModelSource.GitHub, SpeechModels.Get(SpeechModels.XAsr), "tokens.txt"));
    }

    [Fact]
    public void ModelScopeIsTheDefaultForChinese()
    {
        Assert.Equal(SpeechModelSource.ModelScope, SpeechModelSource.Default("zh"));
        Assert.Equal(SpeechModelSource.HuggingFace, SpeechModelSource.Default("en"));
    }

    [Fact]
    public void KokoroUsesAllDictationSourcesWithTheCorrectRepositoryLayout()
    {
        const string name = "kokoro-int8-multi-lang-v1_1";
        foreach (var file in KokoroSpeech.Model.Files)
        {
            Assert.Equal($"https://modelscope.cn/models/rymcu/sherpa-onnx-{name}/resolve/master/{name}/{file.Name}",
                SpeechModelSource.Url(SpeechModelSource.ModelScope, KokoroSpeech.Model, file.Name));
            Assert.Equal($"https://hf-mirror.com/csukuangfj/{name}/resolve/main/{file.Name}",
                SpeechModelSource.Url(SpeechModelSource.HuggingFaceMirror, KokoroSpeech.Model, file.Name));
            Assert.Equal($"https://huggingface.co/csukuangfj/{name}/resolve/main/{file.Name}",
                SpeechModelSource.Url(SpeechModelSource.HuggingFace, KokoroSpeech.Model, file.Name));
        }
    }

    [Fact]
    public void FallsBackToAnotherSourceWhenOneLacksTheModel()
    {
        var parakeet = SpeechModels.Get(SpeechModels.ParakeetLarge);
        Assert.Null(SpeechModelSource.Url(SpeechModelSource.ModelScope, parakeet, "tokens.txt"));
        Assert.Equal([SpeechModelSource.ModelScope, SpeechModelSource.HuggingFaceMirror, SpeechModelSource.HuggingFace],
            SpeechModelSource.Order(SpeechModelSource.ModelScope));
        Assert.Equal("https://hf-mirror.com/csukuangfj/sherpa-onnx-nemo-parakeet-tdt-0.6b-v2-int8/resolve/main/tokens.txt",
            SpeechModelSource.Url(SpeechModelSource.HuggingFaceMirror, parakeet, "tokens.txt"));
        var fastEnglish = SpeechModels.Get(SpeechModels.ParakeetSmall);
        Assert.Equal($"https://modelscope.cn/models/{fastEnglish.ModelScopeRepo}/resolve/master/tokens.txt",
            SpeechModelSource.Url(SpeechModelSource.ModelScope, fastEnglish, "tokens.txt"));
    }

    [Fact]
    public void OlderSpeechModelChoicesMapToAListedModel()
    {
        var settings = new AppSettings { SttModel = "en_parakeet_tdt_ctc_110m_int8", SttDownloadSource = "nowhere" };
        settings.Normalize();
        Assert.Equal(SpeechModels.ParakeetSmall, settings.SttModel);
        Assert.Equal("", settings.SttDownloadSource);

        Assert.Equal(SpeechModels.ParakeetLarge, SpeechModels.Migrate("en_moonshine_tiny_int8"));
        Assert.Equal(SpeechModels.Paraformer, SpeechModels.Migrate("zh_zipformer_ctc_int8_2025_07_03"));
        Assert.Equal(SpeechModels.Paraformer, SpeechModels.Migrate("zh_paraformer_int8"));
    }

    [Fact]
    public void PickerShowsFourModelsAndPreservesAnExistingConformerSelection()
    {
        string[] choices = [SpeechModels.XAsr, SpeechModels.Paraformer, SpeechModels.ParakeetLarge, SpeechModels.ParakeetSmall];
        foreach (var selected in choices)
            Assert.Equal(choices, SpeechModels.Choices(selected).Select(m => m.Key));
        Assert.Equal(choices.Append(SpeechModels.ConformerSmall), SpeechModels.Choices(SpeechModels.ConformerSmall).Select(m => m.Key));
    }

    [Fact]
    public void XAsrIsTheDefaultAndReplacesSavedSenseVoiceSelections()
    {
        Assert.Equal(SpeechModels.XAsr, new AppSettings().SttModel);
        var settings = new AppSettings { SttModel = "zh_sense_voice_small_int8" };
        settings.Normalize();
        Assert.Equal(SpeechModels.XAsr, settings.SttModel);
        var model = SpeechModels.Get(settings.SttModel);
        Assert.Equal(SpeechModelKind.ZipformerTransducer, model.Kind);
        Assert.Equal("encoder-epoch-99-avg-1.int8.onnx", model.ModelFile("encoder"));
        Assert.Equal("decoder-epoch-99-avg-1.onnx", model.ModelFile("decoder"));
        Assert.Equal("joiner-epoch-99-avg-1.int8.onnx", model.ModelFile("joiner"));
    }

    /// <summary>Runs with models in .cache\models and samples in .cache\speech-samples.</summary>
    [Theory]
    [InlineData(SpeechModels.XAsr, "zh.wav")]
    [InlineData(SpeechModels.XAsr, "en.wav")]
    [InlineData(SpeechModels.ConformerSmall, "en.wav")]
    [InlineData(SpeechModels.ParakeetSmall, "en.wav")]
    [InlineData(SpeechModels.ParakeetLarge, "en.wav")]
    [InlineData(SpeechModels.Paraformer, "zh.wav")]
    public void RecognizesSpeech(string model, string sample)
    {
        var samplePath = Path.Combine(Cache, "speech-samples", sample);
        SpeechModels.Root = Path.Combine(Cache, "models");
        if (!File.Exists(samplePath) || !SpeechModels.IsInstalled(SpeechModels.Get(model))) return;

        using var recognizer = new LocalSpeechRecognizer();
        var text = recognizer.Transcribe(model, ReadWav(samplePath));
        File.AppendAllText(Path.Combine(Cache, "speech-results.txt"), $"{model} {sample}: {text}\n");
        Assert.True(text.Count(char.IsLetterOrDigit) >= 5, $"Recognized only '{text}'");
    }

    /// <summary>Set SKYREACH_DOWNLOAD_TEST to a source key (and SKYREACH_DOWNLOAD_MODEL to a model key, default the smallest) to download it into .cache\models.</summary>
    [Fact]
    public async Task DownloadsAndChecksAModel()
    {
        if (Environment.GetEnvironmentVariable("SKYREACH_DOWNLOAD_TEST") is not { Length: > 0 } source) return;
        SpeechModels.Root = Path.Combine(Cache, "models");
        var model = SpeechModels.Get(Environment.GetEnvironmentVariable("SKYREACH_DOWNLOAD_MODEL") is { Length: > 0 } key ? key : SpeechModels.ConformerSmall);
        SpeechModels.Delete(model);
        var reports = new List<SpeechDownloadProgress>();
        await SpeechModelInstaller.InstallAsync(model, source, new SyncProgress(reports.Add), CancellationToken.None);
        Assert.True(SpeechModels.IsInstalled(model));
        Assert.Equal(model.Size, reports[^1].Downloaded);
        Assert.True(File.Exists(Path.Combine(SpeechModels.Directory(model), "manifest.json")));
    }

    private sealed class SyncProgress(Action<SpeechDownloadProgress> report) : IProgress<SpeechDownloadProgress>
    {
        public void Report(SpeechDownloadProgress value) => report(value);
    }

    [Fact]
    public void HotwordsParseAndCompileAgainstSentencePieceVocab()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "skyreach-hw-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var tokensPath = Path.Combine(tempDir, "tokens.txt");
            File.WriteAllText(tokensPath, string.Join('\n', [
                "<blk> 0",
                "▁守 1",
                "▁岸 2",
                "▁人 3",
                "▁C 4",
                "la 5",
                "ud 6",
                "e 7",
                "▁Ch 8",
                "at 9",
                "G 10",
                "P 11",
                "T 12",
            ]));
            var rawPath = Path.Combine(tempDir, "hotwords.txt");
            File.WriteAllText(rawPath, """
                # comment
                Claude :2.5
                ChatGPT
                守岸人 :2.2
                cloud => Claude
                chat GPT => ChatGPT
                """);
            var compiledPath = Path.Combine(tempDir, "compiled.txt");
            var (path, count, rules) = SpeechHotwords.Compile(rawPath, tokensPath, compiledPath);
            Assert.Equal(compiledPath, path);
            Assert.Equal(3, count);
            Assert.Equal(2, rules.Count);
            var lines = File.ReadAllLines(compiledPath);
            Assert.Contains("▁C la ud e :2.5", lines);
            Assert.Contains("▁Ch at G P T", lines);
            Assert.Contains("▁守 ▁岸 ▁人 :2.2", lines);
            Assert.Equal("我用 Claude 和 ChatGPT，不改 icloud", SpeechHotwords.ApplyReplacements("我用 cloud 和 chat GPT，不改 icloud", rules));
        }
        finally { Directory.Delete(tempDir, recursive: true); }
    }

    [Fact]
    public void HotwordLearnerPromotesHotwordsOnFirstHitRulesOnSecondHitAndRespectsCommentBlocks()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "skyreach-learn-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            var hotwordsPath = Path.Combine(tempDir, "stt-hotwords.txt");
            var candidatesPath = Path.Combine(tempDir, "candidates.json");
            File.WriteAllText(hotwordsPath, "# manual\nClaude :3.0\n# BlockedTerm :2.5\n");

            // 1st hit: learns "Kubernetes" hotword immediately, records candidate "cooper net => Kubernetes" without promoting yet.
            var first = SpeechHotwordLearner.Learn(
                "帮我检查一下 cooper net 的部署配置",
                "帮我检查一下 Kubernetes 的部署配置",
                hotwordsPath, candidatesPath);
            Assert.Contains("Kubernetes", first.AddedHotwords);
            Assert.Empty(first.AddedReplacements);
            Assert.Equal(1, first.CandidateUpdates);

            // 2nd hit: promotes "cooper net => Kubernetes" to stt-hotwords.txt, does not duplicate Kubernetes hotword.
            var second = SpeechHotwordLearner.Learn(
                "这个 cooper net 集群状态正常吗",
                "这个 Kubernetes 集群状态正常吗",
                hotwordsPath, candidatesPath);
            Assert.Empty(second.AddedHotwords);
            Assert.Contains("cooper net => Kubernetes", second.AddedReplacements);

            // Equal-length CJK homophone promotes on 2nd hit.
            var cjk1 = SpeechHotwordLearner.Learn("把守暗人的桌宠打开", "把守岸人的桌宠打开", hotwordsPath, candidatesPath);
            Assert.Empty(cjk1.AddedReplacements);
            var cjk2 = SpeechHotwordLearner.Learn("帮我换回守暗人主题", "帮我换回守岸人主题", hotwordsPath, candidatesPath);
            Assert.Contains("守暗人 => 守岸人", cjk2.AddedReplacements);

            // Commented-out term (# BlockedTerm :2.5) must never be re-added.
            var blocked = SpeechHotwordLearner.Learn("打开 block term 设置", "打开 BlockedTerm 设置", hotwordsPath, candidatesPath);
            Assert.DoesNotContain("BlockedTerm", blocked.AddedHotwords);

            // Low-overlap completely unrelated sentences must be ignored.
            var noise = SpeechHotwordLearner.Learn("今天天气真不错啊", "帮我编译一下 Avalonia 项目", hotwordsPath, candidatesPath);
            Assert.Empty(noise.AddedHotwords);
            Assert.Empty(noise.AddedReplacements);

            var finalText = File.ReadAllText(hotwordsPath);
            Assert.Contains("Claude :3.0", finalText);
            Assert.Contains("Kubernetes :2.5", finalText);
            Assert.Contains("cooper net => Kubernetes", finalText);
            Assert.Contains("守暗人 => 守岸人", finalText);
        }
        finally { Directory.Delete(tempDir, recursive: true); }
    }

    /// <summary>16-bit PCM WAV at 16 kHz, mono.</summary>
    private static float[] ReadWav(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var offset = 12;
        while (offset + 8 <= bytes.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(bytes, offset, 4);
            var size = BitConverter.ToInt32(bytes, offset + 4);
            if (id == "data")
            {
                var samples = new float[size / 2];
                for (var i = 0; i < samples.Length; i++) samples[i] = BitConverter.ToInt16(bytes, offset + 8 + i * 2) / 32768f;
                return samples;
            }
            offset += 8 + size;
        }
        throw new InvalidDataException("No data chunk");
    }
}
