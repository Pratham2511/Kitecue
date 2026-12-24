using Kitecue.App;
using Kitecue.Core;
using Xunit;

namespace Kitecue.Tests.Windows;

public sealed class ContentCommandTests
{
    [Theory]
    [InlineData("make your text bigger",29)]
    [InlineData("increase the size of your text",29)]
    [InlineData("decrease the font size",21)]
    [InlineData("set your text to 99",64)]
    [InlineData("set your text to 8",14)]
    public void SizeCommands(string words,int size)=>Assert.Equal(size,new ReplyStyle().Change(words)?.Size);

    [Fact]
    public void PlacementDoesNotStealEditingRequests()
    {
        Assert.Equal(new ReplyStyle(25,1,0),new ReplyStyle().Change("Move your text to the top right."));
        Assert.Null(new ReplyStyle().Change("make the title text bigger in the video"));
        Assert.Null(new ReplyStyle().Change("increase the text size in Notepad"));
    }

    [Theory]
    [InlineData("Scroll down.", "down",3)]
    [InlineData("scroll left a bit","left",1)]
    [InlineData("scroll right 4 steps","right",4)]
    [InlineData("Scroll the page up by 8","up",8)]
    public void DirectScroll(string words,string dir,int amount)=>Assert.Equal((dir,amount),DesktopAgentOrchestrator.ParseScroll(words)!.Value);

    [Fact]
    public void CompoundRequestsStayWithPlanner()
    {
        Assert.Null(DesktopAgentOrchestrator.ParseScroll("scroll down and click More"));
        Assert.Equal(AssistantMode.Do,DesktopAgentOrchestrator.InferMode("Could you draw a diagram?",null));
        Assert.Equal(AssistantMode.Do,DesktopAgentOrchestrator.InferMode("Can you trim this video?",null));
    }

    [Theory]
    [InlineData("scroll","""{"direction":"sideways"}""")]
    [InlineData("scroll","""{"direction":"up","amount":0}""")]
    [InlineData("scroll","""{"direction":"down","amount":12}""")]
    [InlineData("write_document","""{"text":42}""")]
    [InlineData("edit_timeline","""{"operations":[{"op":"render"}]}""")]
    [InlineData("edit_timeline","""{"operations":[{"op":"trim","start":10,"end":2}]}""")]
    [InlineData("edit_timeline","""{"operations":[{"op":"trim","start":1,"end":5,"path":"other"}]}""")]
    public void RejectUnsafeOrInvalidArguments(string tool,string args)=>
        Assert.False(DesktopToolRegistry.ValidateArguments(tool,args,AssistantMode.Do,true).IsValid);

    [Fact]
    public void EditingRequiresDoMode()
    {
        foreach(var mode in new[]{AssistantMode.Ask,AssistantMode.Show})
        foreach(var name in new[]{"write_document","edit_timeline","scroll"})
            Assert.DoesNotContain(DesktopToolRegistry.GetToolsForMode(mode,true),t=>t.Name==name);
    }

    [Fact]
    public void TaskBudgetDefaultsAndOneTimeUpgrade_PreserveCustomValues_AndUpgradeOldDefaultsOnce()
    {
        var fresh = new KitecueSettings();
        Assert.Equal(40, fresh.MaxActionsPerTask);
        Assert.Equal(50, fresh.MaxProviderRequestsPerTask);
        Assert.Equal(300, fresh.MaxTaskDurationSeconds);
        Assert.Equal("Auto", fresh.ModelReasoningEffort);

        var budget = new DesktopAgentBudget();
        Assert.Equal(40, budget.MaxActionsPerTask);
        Assert.Equal(50, budget.MaxProviderRequests);
        Assert.Equal(300, budget.MaxTaskDurationSeconds);

        // Old saved defaults (20 / 25 / 120 and "balanced") upgrade once
        var old20 = new KitecueSettings { BudgetDefaultsVersion = 0, MaxActionsPerTask = 20, MaxProviderRequestsPerTask = 25, MaxTaskDurationSeconds = 120, ModelReasoningEffort = "balanced" };
        Assert.True(SettingsStore.ApplyOneTimeUpgrades(old20, hasBudgetVersionField: false));
        Assert.Equal(40, old20.MaxActionsPerTask);
        Assert.Equal(50, old20.MaxProviderRequestsPerTask);
        Assert.Equal(300, old20.MaxTaskDurationSeconds);
        Assert.Equal("Auto", old20.ModelReasoningEffort);
        Assert.Equal(1, old20.BudgetDefaultsVersion);

        // Saved 10 / 25 / 120 upgrades to 40 / 50 / 300
        var old10 = new KitecueSettings { BudgetDefaultsVersion = 0, MaxActionsPerTask = 10, MaxProviderRequestsPerTask = 25, MaxTaskDurationSeconds = 120 };
        Assert.True(SettingsStore.ApplyOneTimeUpgrades(old10, hasBudgetVersionField: false));
        Assert.Equal(40, old10.MaxActionsPerTask);

        // Custom values remain untouched
        var custom = new KitecueSettings { BudgetDefaultsVersion = 0, MaxActionsPerTask = 15, MaxProviderRequestsPerTask = 30, MaxTaskDurationSeconds = 180 };
        Assert.True(SettingsStore.ApplyOneTimeUpgrades(custom, hasBudgetVersionField: false));
        Assert.Equal(15, custom.MaxActionsPerTask);
        Assert.Equal(30, custom.MaxProviderRequestsPerTask);
        Assert.Equal(180, custom.MaxTaskDurationSeconds);

        // After version >= 1, manually choosing 20 / 25 / 120 is NOT overwritten again
        custom.MaxActionsPerTask = 20;
        custom.MaxProviderRequestsPerTask = 25;
        custom.MaxTaskDurationSeconds = 120;
        Assert.False(SettingsStore.ApplyOneTimeUpgrades(custom, hasBudgetVersionField: true));
        Assert.Equal(20, custom.MaxActionsPerTask);
        Assert.Equal(25, custom.MaxProviderRequestsPerTask);
        Assert.Equal(120, custom.MaxTaskDurationSeconds);
    }

    [Fact]
    public void SpeechSegmenter_RejectsVeryShortOrQuietNoise_AcceptsClearShortStop_AndAbortsLongAudioCleanly()
    {
        using var vad = new FakeConstantVad();
        var seg = new Kitecue.Audio.SpeechSegmenter(
            vad, preRollMs: 64, minSpeechMs: 160, trailingSilenceMs: 160, maxUtteranceMs: 1000, minVoicedRms: 0.008f);
        int finalized = 0, discarded = 0, aborted = 0;
        seg.UtteranceFinalized += (_, _, _) => finalized++;
        seg.NoiseDiscarded += () => discarded++;
        seg.SegmentAborted += _ => aborted++;

        float[] quiet = Enumerable.Repeat(0.001f, 512).ToArray();
        float[] loud = Enumerable.Repeat(0.12f, 512).ToArray();
        float[] silence = new float[512];

        // 1. Quiet 300ms sound -> discarded as noise (RMS below floor)
        vad.Prob = 0.9f;
        for (int i = 0; i < 10; i++) seg.Push16kMono(quiet, TimeSpan.FromMilliseconds(i * 32));
        vad.Prob = 0.0f;
        for (int i = 0; i < 6; i++) seg.Push16kMono(silence, TimeSpan.FromMilliseconds((10 + i) * 32));
        Assert.Equal(0, finalized);
        Assert.Equal(1, discarded);

        // 2. Very short loud click (2 frames = 64ms < 160ms) -> discarded as noise
        vad.Prob = 0.9f;
        for (int i = 0; i < 2; i++) seg.Push16kMono(loud, TimeSpan.FromMilliseconds(i * 32));
        vad.Prob = 0.0f;
        for (int i = 0; i < 6; i++) seg.Push16kMono(silence, TimeSpan.FromMilliseconds((2 + i) * 32));
        Assert.Equal(0, finalized);
        Assert.Equal(2, discarded);

        // 3. Clear ~224ms loud command (like "stop") -> finalized!
        vad.Prob = 0.9f;
        for (int i = 0; i < 7; i++) seg.Push16kMono(loud, TimeSpan.FromMilliseconds(i * 32));
        vad.Prob = 0.0f;
        for (int i = 0; i < 6; i++) seg.Push16kMono(silence, TimeSpan.FromMilliseconds((7 + i) * 32));
        Assert.Equal(1, finalized);

        // 4. Long recording exceeding maxUtteranceMs (1000ms) -> aborts segment cleanly without throwing,
        // and subsequent clear speech STILL finalizes!
        vad.Prob = 0.9f;
        for (int i = 0; i < 32; i++) seg.Push16kMono(loud, TimeSpan.FromMilliseconds(i * 32));
        Assert.Equal(1, aborted);
        vad.Prob = 0.0f;
        for (int i = 0; i < 6; i++) seg.Push16kMono(silence, TimeSpan.FromMilliseconds((32 + i) * 32));
        vad.Prob = 0.9f;
        for (int i = 0; i < 7; i++) seg.Push16kMono(loud, TimeSpan.FromMilliseconds(i * 32));
        vad.Prob = 0.0f;
        for (int i = 0; i < 6; i++) seg.Push16kMono(silence, TimeSpan.FromMilliseconds((7 + i) * 32));
        Assert.Equal(2, finalized);
    }

    [Fact]
    public void WhisperCatalogAndSettings_AreStrictlyEnglishOnly()
    {
        Assert.All(Kitecue.Audio.WhisperModelCatalog.All, m =>
        {
            Assert.Contains(".en-", m.FileName, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("ggml-small-q5_1.bin", m.FileName, StringComparison.OrdinalIgnoreCase);
        });
        Assert.Contains(Kitecue.Audio.WhisperModelCatalog.All, m => m.FileName == "ggml-base.en-q5_1.bin");
        Assert.Contains(Kitecue.Audio.WhisperModelCatalog.All, m => m.FileName == "ggml-small.en-q5_1.bin");

        var legacy = new KitecueSettings { SelectedAsrModel = "ggml-small-q5_1.bin", Language = "auto" };
        Assert.True(SettingsStore.ApplyOneTimeUpgrades(legacy, hasBudgetVersionField: true));
        Assert.Equal("ggml-small.en-q5_1.bin", legacy.SelectedAsrModel);
        Assert.Equal("en", legacy.Language);
    }

    private sealed class FakeConstantVad : IVad
    {
        public float Prob { get; set; }
        public int FrameSizeSamples => 512;
        public int SampleRate => 16000;
        public void Reset() { }
        public float ProcessFrame(ReadOnlySpan<float> frame16k) => Prob;
        public void Dispose() { }
    }
}
