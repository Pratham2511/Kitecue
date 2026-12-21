using System.Text.Json;
using Kitecue.Core;
using Xunit;

namespace Kitecue.Tests.Unit;

public sealed class CoordinateTransformTests
{
    [Theory]
    [InlineData(96, 1.0)]
    [InlineData(120, 1.25)]
    [InlineData(144, 1.5)]
    [InlineData(192, 2.0)]
    public void SimulatedScaling_100_125_150_200_RoundTripsExactly(double dpi, double expectedScale)
    {
        // Simulated layout test (not hardware display)
        var mon = new MonitorInfo("SIM-MON-1", new RectD(0, 0, 1920, 1080), new RectD(0, 0, 1920, 1040), dpi, dpi, true);
        Assert.Equal(expectedScale, mon.ScaleX, 4);

        var ptPx = new PointD(960, 540);
        var dips = CoordinateTransform.VirtualDesktopPxToMonitorLocalDips(ptPx, mon);
        Assert.Equal(960 / expectedScale, dips.X, 4);
        Assert.Equal(540 / expectedScale, dips.Y, 4);

        var back = CoordinateTransform.MonitorLocalDipsToVirtualDesktopPx(dips, mon);
        Assert.Equal(ptPx.X, back.X, 4);
        Assert.Equal(ptPx.Y, back.Y, 4);
    }

    [Fact]
    public void SimulatedMixedDpiAndNegativeOrigin_MapsNormalizedModelPointWithCropAndLetterbox()
    {
        // Left secondary monitor at negative origin (-1920, -200) @ 125% DPI, primary at (0,0) @ 150% DPI
        var leftMon = new MonitorInfo("SIM-LEFT", new RectD(-1920, -200, 1920, 1080), new RectD(-1920, -200, 1920, 1040), 120, 120, false);
        var rightMon = new MonitorInfo("SIM-RIGHT", new RectD(0, 0, 2560, 1440), new RectD(0, 0, 2560, 1400), 144, 144, true);

        // Window sits on negative-origin monitor at (-1500, -100), 1000x800 px
        // Cropped to source rect (100, 50, 800, 600), letterboxed into 1024x1024 model input at (0, 128, 1024, 768)
        var geom = new CaptureGeometry(
            WindowOrClientRectPx: new RectD(-1500, -100, 1000, 800),
            SourceWidthPx: 1000,
            SourceHeightPx: 800,
            CropRectInSourcePx: new RectD(100, 50, 800, 600),
            ModelInputWidthPx: 1024,
            ModelInputHeightPx: 1024,
            LetterboxContentRectInModelPx: new RectD(0, 128, 1024, 768),
            MonitorDpiX: 120,
            MonitorDpiY: 120,
            MonitorOriginPx: new PointD(-1920, -200));

        // Center of letterboxed image (0.5, 0.5) should map to center of crop (100+400, 50+300) = (500, 350) in window -> (-1000, 250) desktop px
        var desktopPt = CoordinateTransform.ModelNormalizedToVirtualDesktopPx(new PointD(0.5, 0.5), geom);
        Assert.Equal(-1000.0, desktopPt.X, 3);
        Assert.Equal(250.0, desktopPt.Y, 3);

        var foundMon = CoordinateTransform.FindMonitorForPoint(desktopPt, [leftMon, rightMon]);
        Assert.Equal("SIM-LEFT", foundMon?.DeviceName);

        var localDips = CoordinateTransform.VirtualDesktopPxToMonitorLocalDips(desktopPt, foundMon!);
        Assert.Equal((-1000.0 - (-1920.0)) / 1.25, localDips.X, 3);
        Assert.Equal((250.0 - (-200.0)) / 1.25, localDips.Y, 3);
    }
}

public sealed class LocalIntentParserTests
{
    private sealed record VoiceCase(int id, string utterance, string intent, string check);

    [Fact]
    public void All20VoiceCases_ParseToExpectedIntentAndSlots()
    {
        var repoRoot = FindRepoRoot();
        var json = File.ReadAllText(Path.Combine(repoRoot, "voice-cases.json"));
        var cases = JsonSerializer.Deserialize<List<VoiceCase>>(json)!;
        Assert.Equal(20, cases.Count);

        foreach (var vc in cases)
        {
            var parsed = LocalIntentParser.Parse(vc.utterance);
            string actual = MapIntentKindToCaseName(parsed.Kind);
            Assert.Equal(vc.intent, actual);
        }

        // Critical slot assertions
        var dur = LocalIntentParser.Parse("Make it thirty seconds, not thirteen");
        Assert.Equal(30, dur.DurationSeconds);
        Assert.Equal(13, dur.RejectedNumber);

        var dict = LocalIntentParser.Parse("Type the words stop recording");
        Assert.Equal(IntentKind.Dictation, dict.Kind);
        Assert.Equal("stop recording", dict.LiteralText);
        Assert.False(LocalIntentParser.IsFastStopPhrase("Type the words stop recording"));

        var title = LocalIntentParser.Parse("Change only the title to Jason's Roof");
        Assert.Equal("Jason's Roof", title.TitleText);

        var range = LocalIntentParser.Parse("Use the part after one minute");
        Assert.Equal(60.0, range.RangeStartSeconds);
        Assert.True(range.NeedsClarification);

        var renderShow = LocalIntentParser.Parse("Show me where I can render");
        Assert.Equal(AssistantMode.Show, renderShow.Mode);
        Assert.Equal(IntentKind.Point, renderShow.Kind);

        var block = LocalIntentParser.Parse("Don't render yet");
        Assert.Equal(SessionConstraints.BlockExport, block.ConstraintAdded);
    }

    [Fact]
    public void ProductionSrc_NeverReferencesFixtureTruth()
    {
        var repoRoot = FindRepoRoot();
        var srcDir = Path.Combine(repoRoot, "src");
        var hits = new List<string>();
        foreach (var file in Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories))
        {
            var content = File.ReadAllText(file);
            if (content.Contains("truth", StringComparison.OrdinalIgnoreCase))
            {
                hits.Add(Path.GetRelativePath(repoRoot, file));
            }
        }
        Assert.Empty(hits);
    }

    private static string MapIntentKindToCaseName(IntentKind kind) => kind switch
    {
        IntentKind.LocalDiagnostic => "local_diagnostic",
        IntentKind.FocusOrLaunch => "focus_or_launch",
        IntentKind.Point => "point",
        IntentKind.Invoke => "invoke",
        IntentKind.PauseReview => "pause_review",
        IntentKind.BlockExport => "block_export",
        IntentKind.Revise => "revise",
        IntentKind.TitleOnly => "title_only",
        IntentKind.Range => "range",
        IntentKind.Duration => "duration",
        IntentKind.CloseApp => "close_app",
        IntentKind.Dictation => "dictation",
        IntentKind.Undo => "undo",
        IntentKind.Font => "font",
        IntentKind.Select => "select",
        IntentKind.Stop => "stop",
        IntentKind.Mute => "mute",
        IntentKind.Review => "review",
        _ => kind.ToString().ToLowerInvariant()
    };

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Kitecue.sln"))) return dir.FullName;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate repo root.");
    }
}

public sealed class ActionSchemaAndPolicyTests
{
    [Fact]
    public void StrictSchema_AcceptsValidSpecRecord_AndRejectsAdditionalProperties()
    {
        const string valid = """
        {"task":"t7","revision":3,"observation":21,"actionId":"a5",
         "op":"invoke","window":"w2","target":"e18",
         "pre":{"enabled":true,"modal":"none"},
         "expect":{"kind":"visible","target":"practice-success"}}
        """;

        var ok = ActionSchemaValidator.ValidateJson(valid, "t7", 3, 21);
        Assert.True(ok.IsValid);
        Assert.Equal(ActionOp.Invoke, ok.Record!.Op);
        Assert.Equal("e18", ok.Record.TargetElementId);

        const string withExtra = """
        {"task":"t7","revision":3,"observation":21,"actionId":"a5",
         "op":"invoke","window":"w2","target":"e18","shellCommand":"calc.exe"}
        """;
        var bad = ActionSchemaValidator.ValidateJson(withExtra, "t7", 3, 21);
        Assert.False(bad.IsValid);
        Assert.Contains("additionalProperties", bad.Error, StringComparison.OrdinalIgnoreCase);

        var staleObs = ActionSchemaValidator.ValidateJson(valid, "t7", 3, 22);
        Assert.False(staleObs.IsValid);
    }

    [Fact]
    public void Policy_BlocksPasswordWrites_AndPreservesBlockExportAcrossReconnect()
    {
        var clock = new FakeClock();
        var reducer = new SessionReducer(clock);
        var policy = new AuthorityPolicy();
        policy.AllowRoutineForSessionApps("Kitecue");

        var win = new WindowIdentity(100, 1234, clock.UtcNow, "Kitecue", "Kitecue Practice", new RectD(0, 0, 800, 600), true, false);
        var pwd = new UiElementInfo("e4", "Edit", "Password", "PwdPracticeSecret", new RectD(10, 10, 200, 30), true, false, IsPassword: true, IsPrivate: true, Value: null, ["Value"], 1);
        var act = new ActionRecord("t1", 1, 1, "a1", ActionOp.SetValue, "Kitecue", "e4", "hunter2", null, new(), new("value"));

        var dec = policy.Evaluate(act, win, pwd, reducer.GetSnapshot());
        Assert.False(dec.Allowed);

        reducer.AddConstraint(SessionConstraints.BlockExport);
        reducer.RecordProviderReconnect("openrouter");
        Assert.True(reducer.HasConstraint(SessionConstraints.BlockExport));

        var expAct = new ActionRecord("t1", 1, 2, "a2", ActionOp.RequestExport, "kdenlive", null, null, null, new(), new("render"), RequiresConfirmation: true);
        var expDec = policy.Evaluate(expAct, win, null, reducer.GetSnapshot(), hasFreshUserConfirmation: true);
        Assert.False(expDec.Allowed);
        Assert.Contains("don't render", expDec.Reason, StringComparison.OrdinalIgnoreCase);
    }
}
