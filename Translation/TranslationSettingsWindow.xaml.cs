using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using WeCapture.Core;

namespace WeCapture.Translation;

public partial class TranslationSettingsWindow : Window
{
    private readonly AppSettings _settings;
    private readonly TranslationSettings _draft;
    private string? _selected;
    private CancellationTokenSource? _testCancellation;

    public TranslationSettingsWindow(AppSettings settings)
    {
        InitializeComponent();
        Icon = IconFactory.WpfIcon;
        _settings = settings;
        _draft = JsonSerializer.Deserialize<TranslationSettings>(JsonSerializer.Serialize(settings.Translation))!;
        LanguageBox.ItemsSource = new[] { "简体中文", "繁體中文", "English", "日本語", "한국어", "Français", "Deutsch", "Español" };
        LanguageBox.Text = _draft.TargetLanguage;
        ProviderBox.ItemsSource = ApiPreset.All;
        ProviderBox.SelectedItem = ApiPreset.All.FirstOrDefault(p => p.Id == _draft.Provider) ?? ApiPreset.All[0];
        Closed += (_, _) => _testCancellation?.Cancel();
    }

    private void CaptureProfile()
    {
        if (_selected == null) return;
        var profile = _draft.CurrentProfile();
        profile.BaseUrl = AddressBox.Text.Trim();
        profile.Model = ModelBox.Text.Trim();
        profile.WriteKey(KeyBox.Password);
        _draft.TargetLanguage = LanguageBox.Text.Trim();
    }

    private void OnProviderChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ProviderBox.SelectedItem is not ApiPreset preset) return;
        CaptureProfile();
        _selected = _draft.Provider = preset.Id;
        var profile = _draft.CurrentProfile();
        AddressBox.Text = profile.BaseUrl;
        ModelBox.Text = profile.Model;
        try { KeyBox.Password = profile.ReadKey(); StatusText.Text = ""; }
        catch (InvalidOperationException ex) { KeyBox.Password = ""; StatusText.Text = ex.Message; }
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var previous = _settings.Translation;
        try
        {
            CaptureProfile();
            _draft.Validate();
            _settings.Translation = _draft;
            _settings.SaveChecked();
            DialogResult = true;
        }
        catch (Exception ex)
        {
            _settings.Translation = previous;
            StatusText.Text = "保存失败：" + ex.Message;
        }
    }

    private async void OnTest(object sender, RoutedEventArgs e)
    {
        if (_testCancellation != null) { _testCancellation.Cancel(); return; }
        using var cancel = new CancellationTokenSource();
        _testCancellation = cancel;
        try
        {
            CaptureProfile();
            _draft.Validate();
            Fields.IsEnabled = SaveButton.IsEnabled = false;
            TestButton.Content = "取消测试";
            StatusText.Text = "正在发送测试文本 Hello…";
            var result = await new TranslationClient().TranslateAsync(new[] { "Hello" }, _draft, cancel.Token);
            StatusText.Text = "连接成功：Hello → " + result[0];
        }
        catch (OperationCanceledException) { StatusText.Text = "测试已取消。"; }
        catch (Exception ex) { StatusText.Text = ex.Message; }
        finally
        {
            Fields.IsEnabled = SaveButton.IsEnabled = true;
            TestButton.Content = "测试连接";
            _testCancellation = null;
        }
    }
}
