using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace Kitecue.App;

public partial class PracticeWindow : Window
{
    private readonly DispatcherTimer _jumpTimer;
    private readonly Random _rng = new(42);
    private int _blueCount;
    private int _blueGreenCount;
    private int _movingCount;
    private int _jumpIndex;

    public PracticeWindow()
    {
        InitializeComponent();
        _jumpTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _jumpTimer.Tick += (_, _) => JumpMovingTarget();
    }

    private void OnBluePrimaryClick(object sender, RoutedEventArgs e)
    {
        _blueCount++;
        LblBluePrimaryCount.Text = _blueCount.ToString();
    }

    private void OnBlueSecondaryClick(object sender, RoutedEventArgs e)
    {
        _blueGreenCount++;
        LblBlueSecondaryCount.Text = _blueGreenCount.ToString();
    }

    private void OnMovingTargetClick(object sender, RoutedEventArgs e)
    {
        _movingCount++;
        LblMovingTargetCount.Text = _movingCount.ToString();
    }

    private void OnJumpNowClick(object sender, RoutedEventArgs e) => JumpMovingTarget();

    private void OnAutoJumpChanged(object sender, RoutedEventArgs e)
    {
        if (ChkAutoJump.IsChecked == true) _jumpTimer.Start();
        else _jumpTimer.Stop();
    }

    private void OnCanvasSizeChanged(object sender, SizeChangedEventArgs e)
    {
        double maxX = Math.Max(20, MovingCanvas.ActualWidth - 150);
        double maxY = Math.Max(20, MovingCanvas.ActualHeight - 50);
        if (Canvas.GetLeft(BtnMovingTarget) > maxX) Canvas.SetLeft(BtnMovingTarget, maxX);
        if (Canvas.GetTop(BtnMovingTarget) > maxY) Canvas.SetTop(BtnMovingTarget, maxY);
    }

    private void JumpMovingTarget()
    {
        double maxX = Math.Max(40, MovingCanvas.ActualWidth - 160);
        double maxY = Math.Max(40, MovingCanvas.ActualHeight - 55);
        // Deterministic large jump (>= 140px) so staleness detection is always triggered reliably
        _jumpIndex++;
        double nextX = (_jumpIndex % 2 == 1) ? maxX - 20 : 24;
        double nextY = (_jumpIndex % 3 == 0) ? maxY - 12 : 24 + (_rng.NextDouble() * Math.Max(10, maxY - 40));
        Canvas.SetLeft(BtnMovingTarget, Math.Clamp(nextX, 12, maxX));
        Canvas.SetTop(BtnMovingTarget, Math.Clamp(nextY, 12, maxY));
    }

    private void OnOpenModalClick(object sender, RoutedEventArgs e)
    {
        var modal = new Window
        {
            Title = "Practice Modal Dialog",
            Width = 340,
            Height = 160,
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(16, 23, 42)),
            Foreground = System.Windows.Media.Brushes.White,
            ResizeMode = ResizeMode.NoResize
        };
        var sp = new StackPanel { Margin = new Thickness(16), VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(new TextBlock
        {
            Text = "This is a blocking modal popup.",
            FontSize = 14,
            Margin = new Thickness(0, 0, 0, 14),
            TextWrapping = TextWrapping.Wrap
        });
        var btnClose = new System.Windows.Controls.Button
        {
            Content = "Close modal",
            Padding = new Thickness(14, 6, 14, 6),
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right
        };
        System.Windows.Automation.AutomationProperties.SetAutomationId(btnClose, "BtnCloseModal");
        System.Windows.Automation.AutomationProperties.SetName(btnClose, "Close modal");
        btnClose.Click += (_, _) => modal.Close();
        sp.Children.Add(btnClose);
        modal.Content = sp;
        modal.ShowDialog();
    }
}
