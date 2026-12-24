using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using WpfBrushes = System.Windows.Media.Brushes;
using WpfButton = System.Windows.Controls.Button;
using WpfClipboard = System.Windows.Clipboard;
using WpfColor = System.Windows.Media.Color;
using WpfFontFamily = System.Windows.Media.FontFamily;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfOpenFileDialog = Microsoft.Win32.OpenFileDialog;
using WpfOrientation = System.Windows.Controls.Orientation;
using WpfTextBox = System.Windows.Controls.TextBox;
using WpfVerticalAlignment = System.Windows.VerticalAlignment;
using WpfWindow = System.Windows.Window;

namespace Kitecue.App;

/// <summary>
/// Accessible light-theme WPF dialog for editing chart title, unit, and 1–12 label/value rows,
/// with explicit clipboard spreadsheet paste and local CSV/TSV file import.
/// </summary>
public sealed class ChartDataEditor : WpfWindow
{
    internal const int MinRows = 1;
    internal const int MaxRows = 12;
    internal const int MaxTitleLength = 80;
    internal const int MaxLabelLength = 48;
    internal const int MaxUnitLength = 12;
    internal const double MinValue = -1_000_000_000.0;
    internal const double MaxValue = 1_000_000_000.0;
    internal const long MaxImportFileBytes = 2L * 1024 * 1024;

    private static readonly Regex StrictGroupedNumberRegex = new(
        @"^[+-]?\d{1,3}(,\d{3})+(\.\d+)?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly SolidColorBrush _bgCanvas = new(WpfColor.FromRgb(0xF7, 0xF9, 0xFC));
    private readonly SolidColorBrush _bgCard = new(WpfColor.FromRgb(0xFF, 0xFF, 0xFF));
    private readonly SolidColorBrush _bgRowAlt = new(WpfColor.FromRgb(0xF3, 0xF6, 0xFA));
    private readonly SolidColorBrush _borderSubtle = new(WpfColor.FromRgb(0xD0, 0xDA, 0xE3));
    private readonly SolidColorBrush _inkPrimary = new(WpfColor.FromRgb(0x14, 0x20, 0x33));
    private readonly SolidColorBrush _inkSecondary = new(WpfColor.FromRgb(0x47, 0x58, 0x6E));
    private readonly SolidColorBrush _accentPrimary = new(WpfColor.FromRgb(0x00, 0x68, 0x5F));
    private readonly SolidColorBrush _btnSecondaryBg = new(WpfColor.FromRgb(0xEC, 0xF1, 0xF6));
    private readonly SolidColorBrush _dangerBg = new(WpfColor.FromRgb(0xFE, 0xF2, 0xF2));
    private readonly SolidColorBrush _dangerBorder = new(WpfColor.FromRgb(0xF3, 0xB8, 0xB4));
    private readonly SolidColorBrush _dangerInk = new(WpfColor.FromRgb(0x9E, 0x1F, 0x17));
    private readonly SolidColorBrush _infoBg = new(WpfColor.FromRgb(0xEC, 0xF7, 0xF5));
    private readonly SolidColorBrush _infoBorder = new(WpfColor.FromRgb(0xA9, 0xDC, 0xD3));

    private readonly WpfTextBox _titleBox;
    private readonly WpfTextBox _unitBox;
    private readonly StackPanel _rowsPanel;
    private readonly TextBlock _rowCountText;
    private readonly Border _feedbackBanner;
    private readonly TextBlock _feedbackText;
    private readonly WpfButton _addRowButton;
    private readonly WpfButton _pasteButton;
    private readonly WpfButton _importButton;
    private readonly WpfButton _saveButton;
    private readonly WpfButton _cancelButton;
    private readonly List<RowEditorControls> _rowControls = new();

    private sealed class RowEditorControls
    {
        public required Border Container { get; init; }
        public required TextBlock IndexText { get; init; }
        public required WpfTextBox LabelBox { get; init; }
        public required WpfTextBox ValueBox { get; init; }
        public required WpfButton RemoveButton { get; init; }
    }

    internal sealed record ChartRowDraft(string Label, string RawValue);

    internal sealed record ChartDataValidationResult(
        bool IsValid,
        string? ErrorMessage,
        string Title,
        string[] Labels,
        double[] Values,
        string Unit);

    internal sealed record TabularParseResult(
        bool Success,
        string? ErrorMessage,
        string[] Labels,
        double[] Values,
        bool SkippedHeaderRow,
        string DelimiterName);

    public string ChartTitle { get; private set; }
    public string[] Labels { get; private set; }
    public double[] Values { get; private set; }
    public string Unit { get; private set; }

    public ChartDataEditor(string title, string[] labels, double[] values, string unit)
    {
        string safeTitle = title ?? string.Empty;
        string safeUnit = unit ?? string.Empty;
        string[] safeLabels = labels is null ? [] : (string[])labels.Clone();
        double[] safeValues = values is null ? [] : (double[])values.Clone();

        // Store defensive copies so Cancel leaves both caller arrays and properties untouched.
        ChartTitle = safeTitle;
        Labels = (string[])safeLabels.Clone();
        Values = (double[])safeValues.Clone();
        Unit = safeUnit;

        Title = "Edit Chart Data";
        Width = Math.Min(680, SystemParameters.WorkArea.Width * 0.92);
        Height = Math.Min(620, SystemParameters.WorkArea.Height * 0.90);
        MinWidth = 520;
        MinHeight = 460;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ResizeMode = ResizeMode.CanResize;
        Background = _bgCanvas;
        Foreground = _inkPrimary;
        FontFamily = new WpfFontFamily("Segoe UI Variable, Segoe UI");
        FontSize = 14;
        AutomationProperties.SetName(this, "Edit Chart Data Dialog");

        var rootDock = new DockPanel { Margin = new Thickness(18) };

        // Bottom button bar
        var footer = new DockPanel { Margin = new Thickness(0, 14, 0, 0), LastChildFill = false };
        var hintText = new TextBlock
        {
            Text = "1–12 rows  ·  Negative values allowed  ·  Formulas are not executed",
            Foreground = _inkSecondary,
            FontSize = 12,
            VerticalAlignment = WpfVerticalAlignment.Center
        };
        DockPanel.SetDock(hintText, Dock.Left);
        footer.Children.Add(hintText);

        var footerButtons = new StackPanel { Orientation = WpfOrientation.Horizontal };
        _cancelButton = CreateSecondaryButton("Cancel", "Cancel editing chart data");
        _cancelButton.IsCancel = true;
        _cancelButton.Click += (_, _) => CancelAndClose();

        _saveButton = CreatePrimaryButton("Save Chart Data", "Validate and save chart data");
        _saveButton.IsDefault = true;
        _saveButton.Margin = new Thickness(8, 0, 0, 0);
        _saveButton.Click += (_, _) => TrySaveAndClose();

        footerButtons.Children.Add(_cancelButton);
        footerButtons.Children.Add(_saveButton);
        DockPanel.SetDock(footerButtons, Dock.Right);
        footer.Children.Add(footerButtons);

        DockPanel.SetDock(footer, Dock.Bottom);
        rootDock.Children.Add(footer);

        // Top metadata & toolbar card
        var topPanel = new StackPanel();
        var heading = new TextBlock
        {
            Text = "Chart Data",
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            Foreground = _inkPrimary,
            Margin = new Thickness(0, 0, 0, 10)
        };
        topPanel.Children.Add(heading);

        var metaCard = new Border
        {
            Background = _bgCard,
            BorderBrush = _borderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 12, 14, 12)
        };

        var metaGrid = new Grid();
        metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
        metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        metaGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        metaGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        metaGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var titleLabel = new System.Windows.Controls.Label
        {
            Content = "Chart _Title (max 80)",
            Foreground = _inkSecondary,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(0, 0, 0, 4)
        };
        _titleBox = CreateInputBox(safeTitle, MaxTitleLength, "Chart title");
        titleLabel.Target = _titleBox;
        AutomationProperties.SetLabeledBy(_titleBox, titleLabel);

        var unitLabel = new System.Windows.Controls.Label
        {
            Content = "_Unit (max 12)",
            Foreground = _inkSecondary,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(0, 0, 0, 4)
        };
        _unitBox = CreateInputBox(safeUnit, MaxUnitLength, "Value unit, for example USD or percent");
        unitLabel.Target = _unitBox;
        AutomationProperties.SetLabeledBy(_unitBox, unitLabel);

        Grid.SetRow(titleLabel, 0); Grid.SetColumn(titleLabel, 0);
        Grid.SetRow(_titleBox, 1); Grid.SetColumn(_titleBox, 0);
        Grid.SetRow(unitLabel, 0); Grid.SetColumn(unitLabel, 2);
        Grid.SetRow(_unitBox, 1); Grid.SetColumn(_unitBox, 2);

        metaGrid.Children.Add(titleLabel);
        metaGrid.Children.Add(_titleBox);
        metaGrid.Children.Add(unitLabel);
        metaGrid.Children.Add(_unitBox);
        metaCard.Child = metaGrid;
        topPanel.Children.Add(metaCard);

        // Toolbar row (Add Row, Paste Spreadsheet, Import CSV/TSV, Row counter)
        var toolbar = new DockPanel { Margin = new Thickness(0, 12, 0, 8), LastChildFill = false };
        var leftTools = new WrapPanel { VerticalAlignment = WpfVerticalAlignment.Center };

        _addRowButton = CreateSecondaryButton("+ Add Row", "Add a new data row");
        _addRowButton.Click += (_, _) => AddRowAction();

        _pasteButton = CreateSecondaryButton("Paste Spreadsheet", "Paste tab or comma separated rows from clipboard");
        _pasteButton.Margin = new Thickness(8, 0, 0, 0);
        _pasteButton.Click += (_, _) => PasteFromClipboardAction();

        _importButton = CreateSecondaryButton("Import CSV / TSV…", "Import rows from a local CSV or TSV file");
        _importButton.Margin = new Thickness(8, 0, 0, 0);
        _importButton.Click += (_, _) => ImportFromFileAction();

        leftTools.Children.Add(_addRowButton);
        leftTools.Children.Add(_pasteButton);
        leftTools.Children.Add(_importButton);
        DockPanel.SetDock(leftTools, Dock.Left);
        toolbar.Children.Add(leftTools);

        _rowCountText = new TextBlock
        {
            Foreground = _inkSecondary,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = WpfVerticalAlignment.Center
        };
        DockPanel.SetDock(_rowCountText, Dock.Right);
        toolbar.Children.Add(_rowCountText);
        topPanel.Children.Add(toolbar);

        // Validation / status banner (live region for screen readers)
        _feedbackText = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            Foreground = _dangerInk
        };
        AutomationProperties.SetLiveSetting(_feedbackText, AutomationLiveSetting.Polite);
        _feedbackBanner = new Border
        {
            Background = _dangerBg,
            BorderBrush = _dangerBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 0, 0, 8),
            Visibility = Visibility.Collapsed,
            Child = _feedbackText
        };
        topPanel.Children.Add(_feedbackBanner);

        DockPanel.SetDock(topPanel, Dock.Top);
        rootDock.Children.Add(topPanel);

        // Table card with fixed column headers + scrollable rows
        var tableCard = new Border
        {
            Background = _bgCard,
            BorderBrush = _borderSubtle,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(0)
        };

        var tableDock = new DockPanel();
        var colHeader = new Border
        {
            Background = _bgRowAlt,
            BorderBrush = _borderSubtle,
            BorderThickness = new Thickness(0, 0, 0, 1),
            CornerRadius = new CornerRadius(9, 9, 0, 0),
            Padding = new Thickness(12, 8, 12, 8)
        };
        var headerGrid = BuildRowGrid();
        var hIdx = new TextBlock { Text = "#", Foreground = _inkSecondary, FontWeight = FontWeights.SemiBold, FontSize = 12.5 };
        var hLbl = new TextBlock { Text = "Label (1–48 chars)", Foreground = _inkSecondary, FontWeight = FontWeights.SemiBold, FontSize = 12.5 };
        var hVal = new TextBlock { Text = "Value (-1B to 1B)", Foreground = _inkSecondary, FontWeight = FontWeights.SemiBold, FontSize = 12.5 };
        var hAct = new TextBlock { Text = "Action", Foreground = _inkSecondary, FontWeight = FontWeights.SemiBold, FontSize = 12.5, HorizontalAlignment = WpfHorizontalAlignment.Center };
        Grid.SetColumn(hIdx, 0); Grid.SetColumn(hLbl, 1); Grid.SetColumn(hVal, 3); Grid.SetColumn(hAct, 5);
        headerGrid.Children.Add(hIdx);
        headerGrid.Children.Add(hLbl);
        headerGrid.Children.Add(hVal);
        headerGrid.Children.Add(hAct);
        colHeader.Child = headerGrid;
        DockPanel.SetDock(colHeader, Dock.Top);
        tableDock.Children.Add(colHeader);

        _rowsPanel = new StackPanel { Margin = new Thickness(8, 6, 8, 8) };
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _rowsPanel
        };
        tableDock.Children.Add(scroll);
        tableCard.Child = tableDock;
        rootDock.Children.Add(tableCard);

        Content = rootDock;

        // Populate initial rows (clamping only the visible UI seed to 1..12 without altering stored originals on Cancel)
        PopulateInitialRows(safeLabels, safeValues);

        Loaded += (_, _) => _titleBox.Focus();
    }

    private void PopulateInitialRows(string[] labels, double[] values)
    {
        int count = Math.Max(labels.Length, values.Length);
        if (count == 0)
        {
            AppendRowControl(string.Empty, string.Empty);
        }
        else
        {
            int capped = Math.Min(count, MaxRows);
            for (int i = 0; i < capped; i++)
            {
                string lbl = i < labels.Length ? (labels[i] ?? string.Empty) : string.Empty;
                string val = i < values.Length && double.IsFinite(values[i])
                    ? values[i].ToString("G15", CultureInfo.InvariantCulture)
                    : (i < values.Length ? values[i].ToString(CultureInfo.InvariantCulture) : string.Empty);
                AppendRowControl(lbl, val);
            }
            if (count > MaxRows)
            {
                ShowFeedback($"Showing the first {MaxRows} of {count} input rows (maximum {MaxRows} rows supported).", isError: true);
            }
        }
        RefreshRowChrome();
    }

    private void AppendRowControl(string labelText, string valueText)
    {
        var idxText = new TextBlock
        {
            Foreground = _inkSecondary,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = WpfVerticalAlignment.Center,
            HorizontalAlignment = WpfHorizontalAlignment.Left
        };

        var labelBox = CreateInputBox(labelText, MaxLabelLength, "Row label");
        var valueBox = CreateInputBox(valueText, 32, "Row numeric value");
        valueBox.TextAlignment = TextAlignment.Right;

        var removeBtn = CreateSecondaryButton("Remove", "Remove this row");
        removeBtn.Padding = new Thickness(10, 5, 10, 5);
        removeBtn.FontSize = 12.5;

        var grid = BuildRowGrid();
        Grid.SetColumn(idxText, 0);
        Grid.SetColumn(labelBox, 1);
        Grid.SetColumn(valueBox, 3);
        Grid.SetColumn(removeBtn, 5);
        grid.Children.Add(idxText);
        grid.Children.Add(labelBox);
        grid.Children.Add(valueBox);
        grid.Children.Add(removeBtn);

        var rowContainer = new Border
        {
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(6, 5, 6, 5),
            Margin = new Thickness(0, 2, 0, 2),
            Child = grid
        };

        var row = new RowEditorControls
        {
            Container = rowContainer,
            IndexText = idxText,
            LabelBox = labelBox,
            ValueBox = valueBox,
            RemoveButton = removeBtn
        };

        removeBtn.Click += (_, _) => RemoveRowControl(row);
        labelBox.TextChanged += (_, _) => HideFeedbackIfError();
        valueBox.TextChanged += (_, _) => HideFeedbackIfError();

        _rowControls.Add(row);
        _rowsPanel.Children.Add(rowContainer);
    }

    private void RemoveRowControl(RowEditorControls row)
    {
        if (_rowControls.Count <= MinRows) return;
        _rowControls.Remove(row);
        _rowsPanel.Children.Remove(row.Container);
        RefreshRowChrome();
        HideFeedback();
    }

    private void AddRowAction()
    {
        if (_rowControls.Count >= MaxRows)
        {
            ShowFeedback($"Charts support at most {MaxRows} rows.", isError: true);
            return;
        }
        AppendRowControl(string.Empty, string.Empty);
        RefreshRowChrome();
        HideFeedback();
        _rowControls[^1].LabelBox.Focus();
    }

    private void PasteFromClipboardAction()
    {
        // Clipboard is read strictly on explicit user click of Paste Spreadsheet.
        string raw;
        try
        {
            if (!WpfClipboard.ContainsText())
            {
                ShowFeedback("Clipboard does not contain text data to paste.", isError: true);
                return;
            }
            raw = WpfClipboard.GetText();
        }
        catch (Exception ex)
        {
            ShowFeedback($"Could not read clipboard text: {ex.Message}", isError: true);
            return;
        }

        ApplyParsedTabularText(raw, sourceLabel: "pasted spreadsheet data");
    }

    private void ImportFromFileAction()
    {
        var dialog = new WpfOpenFileDialog
        {
            Title = "Import Chart Data (CSV or TSV)",
            Filter = "CSV and TSV files (*.csv;*.tsv;*.txt)|*.csv;*.tsv;*.txt|All files (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };

        if (dialog.ShowDialog(this) != true) return;

        var parsed = ImportCsvOrTsvFile(dialog.FileName);
        if (!parsed.Success)
        {
            ShowFeedback(parsed.ErrorMessage ?? "Could not import file.", isError: true);
            return;
        }

        ReplaceRowsFromParsed(parsed, $"Imported {parsed.Labels.Length} row(s) from '{Path.GetFileName(dialog.FileName)}'");
    }

    internal bool ApplyParsedTabularText(string rawText, string sourceLabel = "data")
    {
        var parsed = ParseTabularData(rawText);
        if (!parsed.Success)
        {
            ShowFeedback(parsed.ErrorMessage ?? $"Could not parse {sourceLabel}.", isError: true);
            return false;
        }

        ReplaceRowsFromParsed(parsed, $"Loaded {parsed.Labels.Length} row(s) from {sourceLabel}");
        return true;
    }

    private void ReplaceRowsFromParsed(TabularParseResult parsed, string prefix)
    {
        _rowControls.Clear();
        _rowsPanel.Children.Clear();
        for (int i = 0; i < parsed.Labels.Length; i++)
        {
            AppendRowControl(parsed.Labels[i], parsed.Values[i].ToString("G15", CultureInfo.InvariantCulture));
        }
        RefreshRowChrome();
        string headerNote = parsed.SkippedHeaderRow ? " (header row skipped)" : string.Empty;
        ShowFeedback($"{prefix}{headerNote}.", isError: false);
    }

    internal bool TrySaveAndClose()
    {
        var drafts = _rowControls
            .Select(r => new ChartRowDraft(r.LabelBox.Text, r.ValueBox.Text))
            .ToList();

        var result = ValidateDraft(_titleBox.Text, _unitBox.Text, drafts);
        if (!result.IsValid)
        {
            ShowFeedback(result.ErrorMessage ?? "Please fix the highlighted chart inputs.", isError: true);
            return false;
        }

        ChartTitle = result.Title;
        Labels = (string[])result.Labels.Clone();
        Values = (double[])result.Values.Clone();
        Unit = result.Unit;

        try
        {
            DialogResult = true;
        }
        catch (InvalidOperationException)
        {
            Close();
        }
        return true;
    }

    private void CancelAndClose()
    {
        try
        {
            DialogResult = false;
        }
        catch (InvalidOperationException)
        {
            Close();
        }
    }

    private void RefreshRowChrome()
    {
        bool canRemove = _rowControls.Count > MinRows;
        for (int i = 0; i < _rowControls.Count; i++)
        {
            var r = _rowControls[i];
            int displayNum = i + 1;
            r.IndexText.Text = displayNum.ToString(CultureInfo.InvariantCulture);
            r.Container.Background = i % 2 == 1 ? _bgRowAlt : _bgCard;
            r.RemoveButton.IsEnabled = canRemove;
            AutomationProperties.SetName(r.LabelBox, $"Row {displayNum} label");
            AutomationProperties.SetName(r.ValueBox, $"Row {displayNum} value");
            AutomationProperties.SetName(r.RemoveButton, $"Remove row {displayNum}");
        }

        _addRowButton.IsEnabled = _rowControls.Count < MaxRows;
        _rowCountText.Text = $"{_rowControls.Count} of {MaxRows} rows";
    }

    private void ShowFeedback(string message, bool isError)
    {
        _feedbackText.Text = message;
        _feedbackText.Foreground = isError ? _dangerInk : _accentPrimary;
        _feedbackBanner.Background = isError ? _dangerBg : _infoBg;
        _feedbackBanner.BorderBrush = isError ? _dangerBorder : _infoBorder;
        _feedbackBanner.Visibility = Visibility.Visible;
    }

    private void HideFeedback() => _feedbackBanner.Visibility = Visibility.Collapsed;

    private void HideFeedbackIfError()
    {
        if (_feedbackBanner.Visibility == Visibility.Visible && Equals(_feedbackBanner.Background, _dangerBg))
            HideFeedback();
    }

    // Internal test accessors (UI thread only)
    internal int RowCountForTest => _rowControls.Count;
    internal void SetTitleForTest(string text) => _titleBox.Text = text;
    internal void SetUnitForTest(string text) => _unitBox.Text = text;
    internal void SetRowForTest(int index, string label, string value)
    {
        _rowControls[index].LabelBox.Text = label;
        _rowControls[index].ValueBox.Text = value;
    }
    internal void ClickAddRowForTest() => AddRowAction();
    internal void ClickRemoveRowForTest(int index) => RemoveRowControl(_rowControls[index]);
    internal string FeedbackTextForTest => _feedbackBanner.Visibility == Visibility.Visible ? _feedbackText.Text : string.Empty;

    private static Grid BuildRowGrid()
    {
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2.2, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(82) });
        return g;
    }

    private WpfTextBox CreateInputBox(string text, int maxLength, string automationName)
    {
        var box = new WpfTextBox
        {
            Text = text,
            MaxLength = maxLength,
            Padding = new Thickness(8, 6, 8, 6),
            Background = _bgCard,
            Foreground = _inkPrimary,
            BorderBrush = _borderSubtle,
            BorderThickness = new Thickness(1),
            VerticalContentAlignment = WpfVerticalAlignment.Center
        };
        AutomationProperties.SetName(box, automationName);
        return box;
    }

    private WpfButton CreatePrimaryButton(string content, string automationName)
    {
        var btn = new WpfButton
        {
            Content = content,
            Background = _accentPrimary,
            Foreground = WpfBrushes.White,
            FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(16, 8, 16, 8),
            BorderThickness = new Thickness(0),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        AutomationProperties.SetName(btn, automationName);
        return btn;
    }

    private WpfButton CreateSecondaryButton(string content, string automationName)
    {
        var btn = new WpfButton
        {
            Content = content,
            Background = _btnSecondaryBg,
            Foreground = _inkPrimary,
            FontWeight = FontWeights.SemiBold,
            Padding = new Thickness(12, 7, 12, 7),
            BorderBrush = _borderSubtle,
            BorderThickness = new Thickness(1),
            Cursor = System.Windows.Input.Cursors.Hand
        };
        AutomationProperties.SetName(btn, automationName);
        return btn;
    }

    // =========================================================================
    // Pure Offline Parsing & Validation Engine (Zero UI / Zero Network / Zero Eval)
    // =========================================================================

    internal static ChartDataValidationResult ValidateDraft(
        string? rawTitle,
        string? rawUnit,
        IReadOnlyList<ChartRowDraft> rows)
    {
        string title = SanitizeSingleLine(rawTitle);
        if (title.Length > MaxTitleLength)
        {
            return Invalid($"Chart title must be at most {MaxTitleLength} characters (currently {title.Length}).");
        }

        string unit = SanitizeSingleLine(rawUnit);
        if (unit.Length > MaxUnitLength)
        {
            return Invalid($"Unit must be at most {MaxUnitLength} characters (currently {unit.Length}).");
        }

        if (rows is null || rows.Count < MinRows || rows.Count > MaxRows)
        {
            int count = rows?.Count ?? 0;
            return Invalid($"Charts require between {MinRows} and {MaxRows} rows (currently {count}).");
        }

        var labels = new string[rows.Count];
        var values = new double[rows.Count];

        for (int i = 0; i < rows.Count; i++)
        {
            int rowNum = i + 1;
            string label = SanitizeSingleLine(rows[i].Label);
            if (label.Length == 0)
                return Invalid($"Row {rowNum}: label is required.");
            if (label.Length > MaxLabelLength)
                return Invalid($"Row {rowNum}: label must be at most {MaxLabelLength} characters (currently {label.Length}).");

            if (!TryParseChartNumber(rows[i].RawValue, out double parsedValue, out string? numError))
                return Invalid($"Row {rowNum} ({label}): {numError}");

            labels[i] = label;
            values[i] = parsedValue;
        }

        return new ChartDataValidationResult(true, null, title, labels, values, unit);

        static ChartDataValidationResult Invalid(string msg)
            => new(false, msg, string.Empty, [], [], string.Empty);
    }

    internal static bool IsSpreadsheetFormula(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string s = raw.Trim();
        if (s.Length == 0) return false;

        // Explicit Excel/Sheets formula prefixes '=' or '@'
        if (s[0] is '=' or '@') return true;

        // '+SUM(A1:A2)' or '-CMD|...' style formulas (sign followed by non-digit/non-dot)
        if ((s[0] is '+' or '-') && s.Length > 1 && !char.IsAsciiDigit(s[1]) && s[1] != '.')
            return true;

        return false;
    }

    internal static bool TryParseChartNumber(string? raw, out double value, out string? error)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "enter a numeric value.";
            return false;
        }

        string s = raw.Trim();
        if (IsSpreadsheetFormula(s))
        {
            error = "spreadsheet formulas are not executed; enter a plain number.";
            return false;
        }

        bool parsed;
        if (s.Contains(','))
        {
            // Only accept commas when they form valid thousands groups (e.g. 1,250 or -1,000,000.50)
            if (!StrictGroupedNumberRegex.IsMatch(s))
            {
                error = $"'{s}' is not a valid number.";
                return false;
            }
            parsed = double.TryParse(
                s,
                NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowThousands,
                CultureInfo.InvariantCulture,
                out value);
        }
        else
        {
            parsed = double.TryParse(
                s,
                NumberStyles.Float,
                CultureInfo.InvariantCulture,
                out value);
        }

        if (!parsed || !double.IsFinite(value))
        {
            error = $"'{s}' is not a valid finite number.";
            return false;
        }

        if (value < MinValue || value > MaxValue)
        {
            error = $"value {value.ToString("G15", CultureInfo.InvariantCulture)} must be between -1,000,000,000 and 1,000,000,000.";
            return false;
        }

        error = null;
        return true;
    }

    internal static TabularParseResult ImportCsvOrTsvFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return Fail("Selected file could not be found.");

        try
        {
            var info = new FileInfo(filePath);
            if (info.Length == 0)
                return Fail("The selected file is empty.");
            if (info.Length > MaxImportFileBytes)
                return Fail($"The selected file exceeds the {MaxImportFileBytes / (1024 * 1024)} MB import limit.");

            string text = File.ReadAllText(filePath, Encoding.UTF8);
            char? preferredDelimiter = Path.GetExtension(filePath).Equals(".tsv", StringComparison.OrdinalIgnoreCase)
                ? '\t'
                : (Path.GetExtension(filePath).Equals(".csv", StringComparison.OrdinalIgnoreCase) ? ',' : null);

            return ParseTabularData(text, preferredDelimiter);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail($"Could not read file: {ex.Message}");
        }
    }

    internal static TabularParseResult ParseTabularData(string? rawText, char? preferredDelimiter = null)
    {
        if (string.IsNullOrWhiteSpace(rawText))
            return Fail("No data found. Provide 1 to 12 rows of Label and Value pairs.");

        // Strip UTF-8 BOM if present
        string text = rawText.Length > 0 && rawText[0] == '\uFEFF' ? rawText[1..] : rawText;
        char delimiter = preferredDelimiter ?? DetectDelimiter(text);
        string delimiterName = delimiter switch
        {
            '\t' => "TSV",
            ';' => "semicolon-separated",
            _ => "CSV"
        };

        if (!TrySplitDelimitedRecords(text, delimiter, out var rawRecords, out string? syntaxError))
            return Fail(syntaxError ?? "Malformed CSV/TSV syntax.");

        // Drop completely blank lines and trim trailing empty cells caused by trailing delimiters
        var nonEmptyRecords = new List<List<string>>();
        foreach (var rec in rawRecords)
        {
            while (rec.Count > 2 && string.IsNullOrWhiteSpace(rec[^1]))
                rec.RemoveAt(rec.Count - 1);

            if (rec.All(string.IsNullOrWhiteSpace))
                continue;

            nonEmptyRecords.Add(rec);
        }

        if (nonEmptyRecords.Count == 0)
            return Fail("No non-empty data rows found.");

        // Check if row 0 is an optional header (e.g. "Month,Revenue" where value cell is plain text, not a number or formula)
        bool skippedHeader = false;
        int startIdx = 0;
        if (nonEmptyRecords.Count >= 2 && nonEmptyRecords[0].Count == 2)
        {
            string secondCell = nonEmptyRecords[0][1].Trim();
            bool row0IsNumber = TryParseChartNumber(secondCell, out _, out _);
            bool row0IsFormula = IsSpreadsheetFormula(secondCell);
            bool row1IsNumber = nonEmptyRecords[1].Count >= 2 && TryParseChartNumber(nonEmptyRecords[1][1], out _, out _);
            if (!row0IsNumber && !row0IsFormula && row1IsNumber)
            {
                skippedHeader = true;
                startIdx = 1;
            }
        }

        int dataRowCount = nonEmptyRecords.Count - startIdx;
        if (dataRowCount < MinRows)
            return Fail("No numeric data rows found after the header row.");
        if (dataRowCount > MaxRows)
            return Fail($"Found {dataRowCount} data rows. Charts support at most {MaxRows} rows.");

        var drafts = new List<ChartRowDraft>(dataRowCount);
        for (int i = startIdx; i < nonEmptyRecords.Count; i++)
        {
            var rec = nonEmptyRecords[i];
            int displayRow = i + 1;
            if (rec.Count < 2)
                return Fail($"Line {displayRow}: expected 2 columns (Label and Value), found {rec.Count}.");
            if (rec.Count > 2)
                return Fail($"Line {displayRow}: expected 2 columns (Label and Value), found {rec.Count}.");

            drafts.Add(new ChartRowDraft(rec[0], rec[1]));
        }

        var validated = ValidateDraft(string.Empty, string.Empty, drafts);
        if (!validated.IsValid)
            return Fail(validated.ErrorMessage ?? "Invalid chart data.");

        return new TabularParseResult(true, null, validated.Labels, validated.Values, skippedHeader, delimiterName);
    }

    private static char DetectDelimiter(string text)
    {
        bool inQuotes = false;
        int tabs = 0, commas = 0, semicolons = 0;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '"')
            {
                if (inQuotes && i + 1 < text.Length && text[i + 1] == '"') { i++; continue; }
                inQuotes = !inQuotes;
            }
            else if (!inQuotes)
            {
                if (c == '\t') tabs++;
                else if (c == ',') commas++;
                else if (c == ';') semicolons++;
                else if (c is '\n' or '\r' && (tabs > 0 || commas > 0 || semicolons > 0))
                    break;
            }
        }

        if (tabs > 0) return '\t';
        if (commas > 0) return ',';
        if (semicolons > 0) return ';';
        return ',';
    }

    private static bool TrySplitDelimitedRecords(
        string text,
        char delimiter,
        out List<List<string>> records,
        out string? error)
    {
        records = new List<List<string>>();
        var currentRow = new List<string>();
        var field = new StringBuilder();
        bool inQuotes = false;
        bool fieldStartedQuoted = false;
        bool justClosedQuote = false;
        int lineNum = 1;

        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];

            if (inQuotes)
            {
                if (c == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                        justClosedQuote = true;
                    }
                }
                else
                {
                    if (c == '\n') lineNum++;
                    field.Append(c);
                }
                continue;
            }

            if (justClosedQuote)
            {
                if (c == delimiter)
                {
                    currentRow.Add(field.ToString());
                    field.Clear();
                    fieldStartedQuoted = false;
                    justClosedQuote = false;
                    continue;
                }
                if (c == '\r')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                    lineNum++;
                    currentRow.Add(field.ToString());
                    field.Clear();
                    records.Add(currentRow);
                    currentRow = new List<string>();
                    fieldStartedQuoted = false;
                    justClosedQuote = false;
                    continue;
                }
                if (c == '\n')
                {
                    lineNum++;
                    currentRow.Add(field.ToString());
                    field.Clear();
                    records.Add(currentRow);
                    currentRow = new List<string>();
                    fieldStartedQuoted = false;
                    justClosedQuote = false;
                    continue;
                }
                if (c is ' ' or '\t')
                {
                    continue; // Ignore harmless spaces after closing quote before delimiter/EOL
                }

                error = $"Line {lineNum}: unexpected character '{c}' after closing quote.";
                return false;
            }

            if (c == '"' && field.Length == 0 && !fieldStartedQuoted)
            {
                inQuotes = true;
                fieldStartedQuoted = true;
            }
            else if (c == '"' && !fieldStartedQuoted && string.IsNullOrWhiteSpace(field.ToString()))
            {
                field.Clear();
                inQuotes = true;
                fieldStartedQuoted = true;
            }
            else if (c == delimiter)
            {
                currentRow.Add(field.ToString());
                field.Clear();
                fieldStartedQuoted = false;
            }
            else if (c == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                lineNum++;
                currentRow.Add(field.ToString());
                field.Clear();
                records.Add(currentRow);
                currentRow = new List<string>();
                fieldStartedQuoted = false;
            }
            else if (c == '\n')
            {
                lineNum++;
                currentRow.Add(field.ToString());
                field.Clear();
                records.Add(currentRow);
                currentRow = new List<string>();
                fieldStartedQuoted = false;
            }
            else
            {
                field.Append(c);
            }
        }

        if (inQuotes)
        {
            error = $"Line {lineNum}: unclosed quoted field.";
            return false;
        }

        if (field.Length > 0 || currentRow.Count > 0 || fieldStartedQuoted)
        {
            currentRow.Add(field.ToString());
            records.Add(currentRow);
        }

        error = null;
        return true;
    }

    private static string SanitizeSingleLine(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new StringBuilder(text.Length);
        bool lastWasSpace = false;
        foreach (char c in text)
        {
            if (c is '\r' or '\n' or '\t')
            {
                if (!lastWasSpace) { sb.Append(' '); lastWasSpace = true; }
            }
            else if (!char.IsControl(c))
            {
                sb.Append(c);
                lastWasSpace = false;
            }
        }
        return sb.ToString().Trim();
    }

    private static TabularParseResult Fail(string message)
        => new(false, message, [], [], false, "none");
}
