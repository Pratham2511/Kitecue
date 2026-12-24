using System.Windows;
using System.Windows.Controls;
using Kitecue.Core;
using Kitecue.Providers;
using Combo = System.Windows.Controls.ComboBox;
using Button = System.Windows.Controls.Button;

namespace Kitecue.App;

public sealed partial class SettingsWindow
{
    private CancellationTokenSource? _accountJob;

    private UIElement BuildChatGptAccount()
    {
        var service = new ChatGptPlan(_credentials, _capStore, new SystemClock(), _usage);
        var panel = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        panel.Children.Add(SubHeader("ChatGPT plan"));
        panel.Children.Add(Label("Choose your ChatGPT account in the browser and allow plan usage for Windows desktop control."));

        string Current() => _settings.ChatGptModelId;
        void Select(string id) => _settings.ChatGptModelId = id;

        ModelCapabilityProfile CachedProfile() =>
            _capResolver.GetCachedProfile("chatgpt", service.AccountHash, "chatgpt", Current(), "/v1/responses");

        var badges = CreateBadgeBar(Current().Length > 0 ? CachedProfile() : null);
        panel.Children.Add(badges);

        var status = Label(service.Status);
        panel.Children.Add(Label("ChatGPT reasoning effort"));
        var level = new System.Windows.Controls.ComboBox { ItemsSource = new[] { "Auto", "none", "low", "medium", "high" }, Padding = new Thickness(6) };
        level.SelectedIndex = (string.IsNullOrWhiteSpace(_settings.ModelReasoningEffort) ? "Auto" : _settings.ModelReasoningEffort).ToLowerInvariant() switch
        {
            "none" => 1,
            "low" => 2,
            "medium" => 3,
            "high" => 4,
            _ => 0
        };
        level.SelectionChanged += (_, _) => _settings.ModelReasoningEffort = level.SelectedItem?.ToString() ?? "Auto";
        panel.Children.Add(level);
        var connect = Btn("Continue with ChatGPT");
        var refresh = Btn("Refresh models");
        var disconnect = Btn("Sign out");
        var cancel = Btn("Cancel");
        var change = Btn("Different account");
        var row = new WrapPanel { Margin = new Thickness(0, 10, 0, 6) };
        foreach (var item in new[] { connect, refresh, disconnect, cancel }) row.Children.Add(item);
        panel.Children.Add(row);
        panel.Children.Add(status);
        panel.Children.Add(SubHeader("Model"));

        var models = new Combo { Padding = new Thickness(8), Margin = new Thickness(0, 3, 0, 10) };
        if (Current().Length > 0)
        {
            models.Items.Add(new PlanModel(Current(), Current()));
            models.SelectedIndex = 0;
        }
        models.SelectionChanged += (_, _) =>
        {
            if (models.SelectedItem is PlanModel m)
            {
                Select(m.Id);
                UpdateBadgeBar(badges, CachedProfile());
            }
        };
        panel.Children.Add(models);

        var testRow = new WrapPanel { Margin = new Thickness(0, 2, 0, 6) };
        var test = Btn("Check Capabilities");
        testRow.Children.Add(test);
        panel.Children.Add(testRow);
        panel.Children.Add(Label("Check Capabilities uses plan quota to test chat, tools and vision. Click Save Settings to use this model."));

        change.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
        change.Margin = new Thickness(0, 10, 0, 0);
        panel.Children.Add(change);

        void Busy(bool busy)
        {
            foreach (var element in new FrameworkElement[] { connect, refresh, disconnect, models, change }) element.IsEnabled = !busy;
            test.IsEnabled = !busy;
            cancel.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            change.Visibility = !service.Connected ? Visibility.Visible : Visibility.Collapsed;
        }
        Busy(false);

        async Task Run(Button action)
        {
            if (_accountJob != null) return;
            using var job = _accountJob = new CancellationTokenSource(TimeSpan.FromSeconds(action == connect || action == change ? 180 : 120));
            var ct = job.Token;
            Busy(true);
            try
            {
                if (action == disconnect)
                {
                    var confirmed = await service.DisconnectAsync(ct);
                    models.Items.Clear();
                    Select("");
                    UpdateBadgeBar(badges, null);
                    status.Text = confirmed ? "Signed out of ChatGPT." : "Local sign-out complete. Check remote access in ChatGPT Settings.";
                    return;
                }
                if (action == test)
                {
                    if (Current().Length == 0) { status.Text = "Connect and select a model first."; return; }
                    status.Text = "Probing Chat, Multi-turn Tools, Vision, and reasoning effort on ChatGPT…";
                    var profile = await _capResolver.ProbeAllAsync(service, Current(), includeVisionProbe: true, ct);
                    var (noneOk, _) = await service.ProbeReasoningNoneAsync(Current(), ct);
                    UpdateBadgeBar(badges, profile);
                    status.Text = $"{profile.Summary} (Effort none: {(noneOk ? "supported" : "uses low")})";
                    return;
                }
                if (action == connect || action == change)
                {
                    status.Text = "Finish signing in with ChatGPT in your browser.";
                    await service.SignInAsync(action == change, ct);
                }
                status.Text = "Loading your models…";
                var list = await service.ModelsAsync(ct);
                var wanted = Current();
                models.Items.Clear();
                foreach (var model in list) models.Items.Add(model);
                if (list.Count == 0) { Select(""); status.Text = "No available models were returned for this account."; return; }
                models.SelectedItem = list.FirstOrDefault(m => m.Id == wanted)
                    ?? list[0];
                UpdateBadgeBar(badges, CachedProfile());
                status.Text = service.Status;
            }
            catch (OperationCanceledException) { status.Text = "Cancelled or timed out. Try again."; }
            catch (InvalidOperationException e) { status.Text = e.Message; }
            catch (System.Net.HttpListenerException) { status.Text = "Unable to open the local sign-in callback. Retry sign-in."; }
            catch { status.Text = "Connection failed. Check your browser and network, then retry."; }
            finally { Busy(false); _accountJob = null; }
        }

        foreach (var button in new[] { connect, change, refresh, test, disconnect }) button.Click += async (_, _) => await Run(button);
        cancel.Click += (_, _) => _accountJob?.Cancel();
        panel.IsVisibleChanged += (_, _) => { if (!panel.IsVisible) _accountJob?.Cancel(); };
        return panel;
    }
}
