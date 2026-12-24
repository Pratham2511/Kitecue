using System.IO;
using System.Windows;
using System.Windows.Threading;
using Kitecue.App;
using Xunit;

namespace Kitecue.Tests.Windows;

[Collection("WpfApp")]
public sealed class ChartDataEditorTests
{
    private static readonly Lazy<Dispatcher> SharedStaDispatcher = new(() =>
    {
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sta = new Thread(() =>
        {
            var disp = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(disp));
            if (System.Windows.Application.Current is null)
            {
                _ = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            }
            disp.BeginInvoke(() => ready.TrySetResult(disp));
            Dispatcher.Run();
        })
        {
            IsBackground = true,
            Name = "Kitecue.ChartEditorTest.STA"
        };
        sta.SetApartmentState(ApartmentState.STA);
        sta.Start();
        return ready.Task.GetAwaiter().GetResult();
    });

    [Fact]
    public void ParseTabularData_QuotedCsvWithOptionalHeaderNegativesAndThousands_Succeeds()
    {
        string csv =
            "Category,Net Change\r\n" +
            "\"North, East\",\"1,250.50\"\r\n" +
            "\"South \"\"Core\"\"\",-420.25\r\n" +
            "West,0\r\n" +
            "\"Line\nBreak\",1000000000\r\n" +
            "Floor,-1000000000\r\n";

        var parsed = ChartDataEditor.ParseTabularData(csv);

        Assert.True(parsed.Success, parsed.ErrorMessage);
        Assert.True(parsed.SkippedHeaderRow);
        Assert.Equal("CSV", parsed.DelimiterName);
        Assert.Equal(["North, East", "South \"Core\"", "West", "Line Break", "Floor"], parsed.Labels);
        Assert.Equal([1250.5, -420.25, 0.0, 1_000_000_000.0, -1_000_000_000.0], parsed.Values);
    }

    [Fact]
    public void ParseTabularData_SpreadsheetTsvWithoutHeader_PreservesFirstRow()
    {
        string tsv = "Q1\t-15.5\nQ2\t42.0\nQ3\t18.25\n";

        var parsed = ChartDataEditor.ParseTabularData(tsv);

        Assert.True(parsed.Success, parsed.ErrorMessage);
        Assert.False(parsed.SkippedHeaderRow);
        Assert.Equal("TSV", parsed.DelimiterName);
        Assert.Equal(["Q1", "Q2", "Q3"], parsed.Labels);
        Assert.Equal([-15.5, 42.0, 18.25], parsed.Values);
    }

    [Fact]
    public void ParseTabularData_RejectsSpreadsheetFormulas_WithoutEvaluating()
    {
        foreach (string formulaValue in new[] { "=1+1", "=SUM(A1:A3)", "=CMD|' /C calc'!A0", "@SUM(1,2)", "+SUM(A1:A2)", "-HYPERLINK(\"http://x\")" })
        {
            Assert.True(ChartDataEditor.IsSpreadsheetFormula(formulaValue), $"Expected formula detection for '{formulaValue}'.");
            string escapedCsv = $"\"{formulaValue.Replace("\"", "\"\"")}\"";
            var parsedCsv = ChartDataEditor.ParseTabularData($"Row A,{escapedCsv}\n");
            Assert.False(parsedCsv.Success);
            Assert.Contains("formula", parsedCsv.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

            var parsedTsv = ChartDataEditor.ParseTabularData($"Row A\t{formulaValue}\n");
            Assert.False(parsedTsv.Success);
            Assert.Contains("formula", parsedTsv.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
        }

        // Plain negative/positive numbers must NOT be flagged as formulas
        Assert.False(ChartDataEditor.IsSpreadsheetFormula("-42.5"));
        Assert.False(ChartDataEditor.IsSpreadsheetFormula("+18.75"));
        Assert.False(ChartDataEditor.IsSpreadsheetFormula("-.5"));

        // Formula-looking text in a label is kept as inert literal text, never evaluated to "2"
        var literalLabel = ChartDataEditor.ParseTabularData("=1+1,50\n");
        Assert.True(literalLabel.Success, literalLabel.ErrorMessage);
        Assert.Equal("=1+1", literalLabel.Labels[0]);
        Assert.Equal(50.0, literalLabel.Values[0]);
    }

    [Fact]
    public void ValidateDraft_EnforcesLimits_Bounds_NonFinite_AndMalformedNumbers()
    {
        // Valid boundary values: 12 rows, 80-char title, 12-char unit, 48-char label, +/- 1 billion
        string maxTitle = new('T', 80);
        string maxUnit = new('U', 12);
        string maxLabel = new('L', 48);
        var twelveRows = Enumerable.Range(1, 12)
            .Select(i => new ChartDataEditor.ChartRowDraft(i == 1 ? maxLabel : $"Item {i}", i == 1 ? "-1000000000" : (i == 2 ? "1000000000" : (i * 10).ToString())))
            .ToList();

        var ok = ChartDataEditor.ValidateDraft(maxTitle, maxUnit, twelveRows);
        Assert.True(ok.IsValid, ok.ErrorMessage);
        Assert.Equal(12, ok.Labels.Length);
        Assert.Equal(-1_000_000_000.0, ok.Values[0]);
        Assert.Equal(1_000_000_000.0, ok.Values[1]);

        // 0 rows and 13 rows rejected
        Assert.False(ChartDataEditor.ValidateDraft("Title", "USD", []).IsValid);
        var thirteenRows = twelveRows.Append(new ChartDataEditor.ChartRowDraft("Item 13", "5")).ToList();
        Assert.False(ChartDataEditor.ValidateDraft("Title", "USD", thirteenRows).IsValid);

        // Title > 80, Unit > 12, Label > 48, empty label rejected
        Assert.False(ChartDataEditor.ValidateDraft(new string('T', 81), "USD", [new("A", "1")]).IsValid);
        Assert.False(ChartDataEditor.ValidateDraft("Title", new string('U', 13), [new("A", "1")]).IsValid);
        Assert.False(ChartDataEditor.ValidateDraft("Title", "USD", [new(new string('L', 49), "1")]).IsValid);
        Assert.False(ChartDataEditor.ValidateDraft("Title", "USD", [new("   ", "1")]).IsValid);

        // Out-of-range, non-finite, malformed thousands grouping rejected
        foreach (string badNum in new[] { "1000000000.01", "-1000000001", "NaN", "Infinity", "-Infinity", "1,2", "12,34", "abc", "" })
        {
            var res = ChartDataEditor.ValidateDraft("Title", "", [new("Item", badNum)]);
            Assert.False(res.IsValid, $"Expected rejection for value '{badNum}'.");
        }
    }

    [Fact]
    public void ParseTabularData_RejectsUnclosedQuotes_TooManyRows_AndWrongColumnCount()
    {
        var unclosed = ChartDataEditor.ParseTabularData("\"Broken,10\n");
        Assert.False(unclosed.Success);
        Assert.Contains("unclosed", unclosed.ErrorMessage!, StringComparison.OrdinalIgnoreCase);

        string thirteenCsv = string.Join('\n', Enumerable.Range(1, 13).Select(i => $"R{i},{i}"));
        var tooMany = ChartDataEditor.ParseTabularData(thirteenCsv);
        Assert.False(tooMany.Success);
        Assert.Contains("12", tooMany.ErrorMessage!);

        var threeCols = ChartDataEditor.ParseTabularData("A,10,extra\n");
        Assert.False(threeCols.Success);
        Assert.Contains("2 columns", threeCols.ErrorMessage!);

        var oneCol = ChartDataEditor.ParseTabularData("OnlyLabel\n");
        Assert.False(oneCol.Success);
        Assert.Contains("2 columns", oneCol.ErrorMessage!);
    }

    [Fact]
    public void ImportCsvOrTsvFile_LoadsLocalCsvAndTsvOffline_AndRejectsMissingOrEmpty()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "kitecue_chart_io_" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(tmpDir);
        try
        {
            string csvPath = Path.Combine(tmpDir, "metrics.csv");
            File.WriteAllText(csvPath, "Month,Delta\nJan,-12.5\nFeb,30.25\n");
            var csvRes = ChartDataEditor.ImportCsvOrTsvFile(csvPath);
            Assert.True(csvRes.Success, csvRes.ErrorMessage);
            Assert.True(csvRes.SkippedHeaderRow);
            Assert.Equal(["Jan", "Feb"], csvRes.Labels);
            Assert.Equal([-12.5, 30.25], csvRes.Values);

            string tsvPath = Path.Combine(tmpDir, "metrics.tsv");
            File.WriteAllText(tsvPath, "Alpha\t100\nBeta\t-50\n");
            var tsvRes = ChartDataEditor.ImportCsvOrTsvFile(tsvPath);
            Assert.True(tsvRes.Success, tsvRes.ErrorMessage);
            Assert.False(tsvRes.SkippedHeaderRow);
            Assert.Equal(["Alpha", "Beta"], tsvRes.Labels);
            Assert.Equal([100.0, -50.0], tsvRes.Values);

            string emptyPath = Path.Combine(tmpDir, "empty.csv");
            File.WriteAllText(emptyPath, "");
            Assert.False(ChartDataEditor.ImportCsvOrTsvFile(emptyPath).Success);
            Assert.False(ChartDataEditor.ImportCsvOrTsvFile(Path.Combine(tmpDir, "missing.csv")).Success);
        }
        finally
        {
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    [Fact]
    [Trait("Category", "WindowsUI")]
    public async Task ChartDataEditor_SaveReturnsCopiedArrays_AndCancelPreservesOriginals()
    {
        var dispatcher = SharedStaDispatcher.Value;

        await dispatcher.InvokeAsync(() =>
        {
            // 1. Cancel leaves caller's original arrays AND editor properties untouched
            string[] origLabels = ["Jan", "Feb"];
            double[] origValues = [10.0, -5.0];
            var editorCancel = new ChartDataEditor("Quarterly", origLabels, origValues, "USD");
            editorCancel.SetTitleForTest("Modified Title");
            editorCancel.SetUnitForTest("EUR");
            editorCancel.SetRowForTest(0, "Changed", "999");
            editorCancel.ClickAddRowForTest();
            Assert.Equal(3, editorCancel.RowCountForTest);

            // Simulate Cancel (without saving)
            Assert.Equal("Quarterly", editorCancel.ChartTitle);
            Assert.Equal("USD", editorCancel.Unit);
            Assert.Equal(["Jan", "Feb"], editorCancel.Labels);
            Assert.Equal([10.0, -5.0], editorCancel.Values);
            Assert.Equal(["Jan", "Feb"], origLabels);
            Assert.Equal([10.0, -5.0], origValues);
            Assert.NotSame(origLabels, editorCancel.Labels);
            Assert.NotSame(origValues, editorCancel.Values);

            // 2. Invalid edit blocks Save with visible error feedback, then valid edit saves copied arrays
            var editorSave = new ChartDataEditor("Initial", origLabels, origValues, "%");
            editorSave.SetRowForTest(1, "Feb", "=SUM(A1:A2)");
            Assert.False(editorSave.TrySaveAndClose());
            Assert.Contains("formula", editorSave.FeedbackTextForTest, StringComparison.OrdinalIgnoreCase);

            // Apply valid spreadsheet text via parser helper, verify rows update, add/remove works, and Save succeeds
            Assert.True(editorSave.ApplyParsedTabularText("Quarter,Growth\nQ1,-8.5\nQ2,14.25\n", "test"));
            Assert.Equal(2, editorSave.RowCountForTest);
            editorSave.SetTitleForTest("Growth 2026");
            editorSave.SetUnitForTest("%");
            editorSave.ClickAddRowForTest();
            editorSave.SetRowForTest(2, "Q3", "21");
            editorSave.ClickRemoveRowForTest(1); // Remove Q2
            Assert.Equal(2, editorSave.RowCountForTest);

            Assert.True(editorSave.TrySaveAndClose());
            Assert.Equal("Growth 2026", editorSave.ChartTitle);
            Assert.Equal("%", editorSave.Unit);
            Assert.Equal(["Q1", "Q3"], editorSave.Labels);
            Assert.Equal([-8.5, 21.0], editorSave.Values);

            // Caller's original input arrays remain untouched after Save
            Assert.Equal(["Jan", "Feb"], origLabels);
            Assert.Equal([10.0, -5.0], origValues);

            // 3. Modal ShowDialog(): Save returns DialogResult == true with copied arrays; Cancel returns false with originals untouched
            var modalSave = new ChartDataEditor("Modal Save", origLabels, origValues, "pts")
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -15000,
                Top = 0,
                ShowActivated = false,
                ShowInTaskbar = false
            };
            modalSave.Loaded += (_, _) =>
            {
                modalSave.SetRowForTest(0, "Alpha", "12.5");
                modalSave.TrySaveAndClose();
            };
            bool? saveResult = modalSave.ShowDialog();
            Assert.True(saveResult);
            Assert.Equal(["Alpha", "Feb"], modalSave.Labels);
            Assert.Equal([12.5, -5.0], modalSave.Values);
            Assert.NotSame(origLabels, modalSave.Labels);
            Assert.NotSame(origValues, modalSave.Values);
            Assert.Equal(["Jan", "Feb"], origLabels);

            var modalCancel = new ChartDataEditor("Modal Cancel", origLabels, origValues, "pts")
            {
                WindowStartupLocation = WindowStartupLocation.Manual,
                Left = -15000,
                Top = 0,
                ShowActivated = false,
                ShowInTaskbar = false
            };
            modalCancel.Loaded += (_, _) =>
            {
                modalCancel.SetTitleForTest("Unsaved");
                modalCancel.SetRowForTest(0, "Ignored", "999");
                modalCancel.DialogResult = false;
            };
            bool? cancelResult = modalCancel.ShowDialog();
            Assert.False(cancelResult);
            Assert.Equal("Modal Cancel", modalCancel.ChartTitle);
            Assert.Equal(["Jan", "Feb"], modalCancel.Labels);
            Assert.Equal([10.0, -5.0], modalCancel.Values);
        });
    }
}
