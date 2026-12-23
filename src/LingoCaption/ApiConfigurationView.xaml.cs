using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LingoCaption.Models;
using LingoCaption.Services;
using LingoCaption.Translation;

namespace LingoCaption;

/// <summary>提供阿里云百炼 API Key 与端点地址的配置界面。</summary>
public partial class ApiConfigurationView : UserControl
{
    private ApiCredentialService? _credentialService;
    private IApiConnectionTestService? _connectionTestService;
    private ApiCredentials _savedCredentials = ApiCredentials.Empty;
    private CancellationTokenSource? _testCancellation;
    private bool _isApiKeyVisible;
    private bool _isSyncingApiKey;
    private bool _externalBusy;
    private bool _isTesting;
    private bool _hasSavedCredentials;
    private bool _hasConfigurationError;

    public ApiConfigurationView()
    {
        InitializeComponent();
        ApplyControlState();
    }

    public event EventHandler? ConfigurationChanged;

    public void AttachCredentialService(ApiCredentialService credentialService)
    {
        ArgumentNullException.ThrowIfNull(credentialService);
        _credentialService = credentialService;
        LoadSavedInputs();
    }

    public void AttachConnectionTestService(IApiConnectionTestService connectionTestService)
    {
        ArgumentNullException.ThrowIfNull(connectionTestService);
        _connectionTestService = connectionTestService;
        ApplyControlState();
    }

    public void SetExternalBusy(bool isBusy)
    {
        _externalBusy = isBusy;
        if (isBusy)
        {
            CancelConnectionTest();
        }

        ApplyControlState();
    }

    public void CancelConnectionTest()
    {
        var cancellation = Interlocked.Exchange(ref _testCancellation, null);
        if (cancellation is null)
        {
            return;
        }

        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void HideApiKey()
    {
        if (!_isApiKeyVisible)
        {
            return;
        }

        _isApiKeyVisible = false;
        UpdateApiKeyVisibilityUi();
    }

    public void RefreshStatus(
        AliyunBailianOptions effectiveOptions,
        string? configurationError)
    {
        ArgumentNullException.ThrowIfNull(effectiveOptions);
        _hasSavedCredentials = _credentialService?.HasSavedCredentials == true;

        if (!string.IsNullOrWhiteSpace(configurationError))
        {
            _hasConfigurationError = true;
            SetStatus("配置异常", "DangerBrush");
            ActiveSourceText.Text = $"配置加载失败：{configurationError}";
            ShowFeedback(configurationError, isError: true);
            ApplyControlState();
            return;
        }

        _hasConfigurationError = false;

        var isEffectiveValid = TryDescribeEffectiveOptions(effectiveOptions, out var summary);
        if (_hasSavedCredentials)
        {
            if (isEffectiveValid)
            {
                SetStatus("已配置", "SuccessBrush");
                ActiveSourceText.Text = $"当前生效来源：界面保存的加密配置（{summary}）。";
            }
            else
            {
                SetStatus("配置异常", "DangerBrush");
                ActiveSourceText.Text = "界面保存的凭据不完整或格式无效，请检查后重新保存。";
            }
        }
        else if (isEffectiveValid)
        {
            SetStatus("已配置（本地文件）", "SuccessBrush");
            ActiveSourceText.Text =
                $"当前生效来源：本地配置文件 appsettings.local.json（{summary}）。如需更换账号，可直接在上方填写并保存。";
        }
        else
        {
            SetStatus("未配置", "TextMutedBrush");
            ActiveSourceText.Text = "当前尚未配置有效凭据。填写上方 API Key 与端点地址并保存后即可开始使用。";
        }

        ApplyControlState();
    }

    internal bool TrySaveFromUi()
    {
        if (_credentialService is null || _externalBusy || _isTesting)
        {
            return false;
        }

        var rawApiKey = _isApiKeyVisible ? ApiKeyTextBox.Text : ApiKeyPasswordBox.Password;
        if (!AliyunBailianEndpoint.TryValidateApiKey(rawApiKey, out var normalizedApiKey, out var apiKeyError))
        {
            ShowFeedback(apiKeyError, isError: true);
            FocusApiKeyInput();
            return false;
        }

        var rawEndpoint = EndpointTextBox.Text.Trim();
        if (!AliyunBailianEndpoint.TryParse(rawEndpoint, out var parsedEndpoint, out var endpointError))
        {
            ShowFeedback(endpointError, isError: true);
            EndpointTextBox.Focus();
            return false;
        }

        try
        {
            var saved = new ApiCredentials(normalizedApiKey, rawEndpoint);
            _credentialService.Save(saved);
            _savedCredentials = saved;
            SetApiKeyInputs(normalizedApiKey);
            EndpointTextBox.Text = rawEndpoint;
            UpdateEndpointPreview();
            _hasSavedCredentials = true;
            ConfigurationChanged?.Invoke(this, EventArgs.Empty);
            if (!_hasConfigurationError)
            {
                ShowFeedback(
                    $"配置已保存并立即生效（{parsedEndpoint!.SummaryDescription}）。",
                    isError: false);
            }

            return true;
        }
        catch (Exception ex)
        {
            ShowFeedback(ex.Message, isError: true);
            return false;
        }
    }

    internal async Task<ApiConnectionTestResult?> TestConnectionFromUiAsync()
    {
        if (_connectionTestService is null || _externalBusy || _isTesting)
        {
            return null;
        }

        var rawApiKey = _isApiKeyVisible ? ApiKeyTextBox.Text : ApiKeyPasswordBox.Password;
        if (!AliyunBailianEndpoint.TryValidateApiKey(rawApiKey, out var normalizedApiKey, out var apiKeyError))
        {
            ShowFeedback(apiKeyError, isError: true);
            FocusApiKeyInput();
            return new ApiConnectionTestResult(false, apiKeyError);
        }

        var rawEndpoint = EndpointTextBox.Text.Trim();
        if (!AliyunBailianEndpoint.TryParse(rawEndpoint, out _, out var endpointError))
        {
            ShowFeedback(endpointError, isError: true);
            EndpointTextBox.Focus();
            return new ApiConnectionTestResult(false, endpointError);
        }

        var cancellation = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _testCancellation, cancellation);
        previous?.Cancel();

        _isTesting = true;
        ApplyControlState();
        ShowInfoFeedback("正在测试 API Key 与端点连接，请稍候…");
        try
        {
            var result = await _connectionTestService.TestAsync(
                normalizedApiKey,
                rawEndpoint,
                cancellation.Token);
            if (result.IsSuccess)
            {
                var matchesSaved = _hasSavedCredentials
                    && string.Equals(_savedCredentials.ApiKey, normalizedApiKey, StringComparison.Ordinal)
                    && string.Equals(_savedCredentials.Endpoint, rawEndpoint, StringComparison.Ordinal);
                var message = matchesSaved
                    ? result.Message
                    : $"{result.Message} 尚未保存，请点击“保存配置”生效。";
                ShowFeedback(message, isError: false);
            }
            else
            {
                ShowFeedback(result.Message, isError: true);
            }

            return result;
        }
        catch (OperationCanceledException)
        {
            HideFeedback();
            return null;
        }
        catch (ObjectDisposedException) when (cancellation.IsCancellationRequested)
        {
            HideFeedback();
            return null;
        }
        catch (Exception ex)
        {
            ShowFeedback(ex.Message, isError: true);
            return new ApiConnectionTestResult(false, ex.Message);
        }
        finally
        {
            Interlocked.CompareExchange(ref _testCancellation, null, cancellation);
            cancellation.Dispose();
            _isTesting = false;
            ApplyControlState();
        }
    }

    internal bool ClearSavedCredentialsCore()
    {
        if (_credentialService is null || _externalBusy || _isTesting)
        {
            return false;
        }

        try
        {
            _credentialService.Clear();
            _savedCredentials = ApiCredentials.Empty;
            SetApiKeyInputs(string.Empty);
            EndpointTextBox.Text = string.Empty;
            HideApiKey();
            UpdateEndpointPreview();
            _hasSavedCredentials = false;
            ConfigurationChanged?.Invoke(this, EventArgs.Empty);
            if (!_hasConfigurationError)
            {
                ShowFeedback("已清除通过界面保存的 API 配置。", isError: false);
            }

            return true;
        }
        catch (Exception ex)
        {
            ShowFeedback(ex.Message, isError: true);
            return false;
        }
    }

    private void LoadSavedInputs()
    {
        if (_credentialService is null)
        {
            return;
        }

        _hasSavedCredentials = _credentialService.HasSavedCredentials;
        if (!_hasSavedCredentials)
        {
            _savedCredentials = ApiCredentials.Empty;
            SetApiKeyInputs(string.Empty);
            EndpointTextBox.Text = string.Empty;
            UpdateEndpointPreview();
            ApplyControlState();
            return;
        }

        try
        {
            var credentials = _credentialService.Load();
            _savedCredentials = credentials;
            SetApiKeyInputs(credentials.ApiKey);
            EndpointTextBox.Text = credentials.Endpoint;
            UpdateEndpointPreview();
        }
        catch (InvalidOperationException ex)
        {
            _savedCredentials = ApiCredentials.Empty;
            SetApiKeyInputs(string.Empty);
            EndpointTextBox.Text = string.Empty;
            UpdateEndpointPreview();
            ShowFeedback(ex.Message, isError: true);
        }

        ApplyControlState();
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        _ = TrySaveFromUi();
    }

    private async void TestConnectionButton_Click(object sender, RoutedEventArgs e)
    {
        _ = await TestConnectionFromUiAsync();
    }

    private void ClearButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_hasSavedCredentials || _externalBusy || _isTesting)
        {
            return;
        }

        if (MessageBox.Show(
                "确定清除通过界面保存的 API Key 与端点地址吗？清除后若程序目录存在 appsettings.local.json，将自动回退读取本地文件配置。",
                "清除已保存配置",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        _ = ClearSavedCredentialsCore();
    }

    private void ToggleApiKeyVisibilityButton_Click(object sender, RoutedEventArgs e)
    {
        _isApiKeyVisible = !_isApiKeyVisible;
        UpdateApiKeyVisibilityUi();
        FocusApiKeyInput();
    }

    private void ApiKeyPasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_isSyncingApiKey)
        {
            return;
        }

        _isSyncingApiKey = true;
        try
        {
            ApiKeyTextBox.Text = ApiKeyPasswordBox.Password;
        }
        finally
        {
            _isSyncingApiKey = false;
        }

        HideFeedback();
    }

    private void ApiKeyTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_isSyncingApiKey)
        {
            return;
        }

        _isSyncingApiKey = true;
        try
        {
            ApiKeyPasswordBox.Password = ApiKeyTextBox.Text;
        }
        finally
        {
            _isSyncingApiKey = false;
        }

        HideFeedback();
    }

    private void EndpointTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateEndpointPreview();
        HideFeedback();
    }

    private void SetApiKeyInputs(string value)
    {
        _isSyncingApiKey = true;
        try
        {
            ApiKeyPasswordBox.Password = value;
            ApiKeyTextBox.Text = value;
        }
        finally
        {
            _isSyncingApiKey = false;
        }
    }

    private void UpdateApiKeyVisibilityUi()
    {
        ApiKeyPasswordBox.Visibility = _isApiKeyVisible ? Visibility.Collapsed : Visibility.Visible;
        ApiKeyTextBox.Visibility = _isApiKeyVisible ? Visibility.Visible : Visibility.Collapsed;
        ToggleApiKeyVisibilityButton.Content = _isApiKeyVisible ? "隐藏" : "显示";
    }

    private void FocusApiKeyInput()
    {
        if (_isApiKeyVisible)
        {
            ApiKeyTextBox.Focus();
            ApiKeyTextBox.CaretIndex = ApiKeyTextBox.Text.Length;
        }
        else
        {
            ApiKeyPasswordBox.Focus();
        }
    }

    private void UpdateEndpointPreview()
    {
        var rawEndpoint = EndpointTextBox.Text.Trim();
        if (string.IsNullOrEmpty(rawEndpoint))
        {
            EndpointPreviewText.Visibility = Visibility.Collapsed;
            EndpointPreviewText.Text = string.Empty;
            return;
        }

        if (AliyunBailianEndpoint.TryParse(rawEndpoint, out var parsed, out var errorMessage))
        {
            EndpointPreviewText.Text = $"已识别：{parsed!.SummaryDescription}";
            EndpointPreviewText.Foreground = ResolveBrush("SuccessBrush", Color.FromRgb(19, 119, 83));
            EndpointPreviewText.Visibility = Visibility.Visible;
        }
        else
        {
            EndpointPreviewText.Text = errorMessage;
            EndpointPreviewText.Foreground = ResolveBrush("DangerBrush", Color.FromRgb(184, 51, 47));
            EndpointPreviewText.Visibility = Visibility.Visible;
        }
    }

    private void ApplyControlState()
    {
        var editable = !_externalBusy && !_isTesting && _credentialService is not null;
        ApiKeyPasswordBox.IsEnabled = editable;
        ApiKeyTextBox.IsEnabled = editable;
        EndpointTextBox.IsEnabled = editable;
        ToggleApiKeyVisibilityButton.IsEnabled = editable;
        SaveButton.IsEnabled = editable;
        ClearButton.IsEnabled = editable && _hasSavedCredentials;
        TestConnectionButton.IsEnabled = !_externalBusy && !_isTesting && _connectionTestService is not null;
        TestConnectionButton.Content = _isTesting ? "测试中…" : "测试连接";
        ActionHintText.Text = _externalBusy
            ? "实时字幕或视频总结任务正在运行，请先停止任务后再修改 API 配置。"
            : _isTesting
                ? "正在连接阿里云百炼校验当前 API Key 与端点地址…"
                : "保存后立即生效，无需重启应用。";
    }

    private void SetStatus(string text, string brushResourceKey)
    {
        StatusText.Text = text;
        var fallback = brushResourceKey switch
        {
            "SuccessBrush" => Color.FromRgb(19, 119, 83),
            "DangerBrush" => Color.FromRgb(184, 51, 47),
            _ => Color.FromRgb(107, 107, 107)
        };
        StatusDot.Fill = ResolveBrush(brushResourceKey, fallback);
    }

    private void ShowInfoFeedback(string message)
    {
        FeedbackText.Text = message;
        FeedbackText.Foreground = ResolveBrush("TextPrimaryBrush", Color.FromRgb(32, 32, 32));
        FeedbackBorder.Background = ResolveBrush("PrimarySoftBrush", Color.FromRgb(245, 245, 245));
        FeedbackBorder.BorderBrush = ResolveBrush("BorderBrush", Color.FromRgb(229, 229, 229));
        FeedbackBorder.Visibility = Visibility.Visible;
    }

    private void ShowFeedback(string message, bool isError)
    {
        FeedbackText.Text = message;
        FeedbackText.Foreground = isError
            ? ResolveBrush("DangerBrush", Color.FromRgb(184, 51, 47))
            : ResolveBrush("SuccessBrush", Color.FromRgb(19, 119, 83));
        FeedbackBorder.Background = new SolidColorBrush(
            isError ? Color.FromRgb(255, 244, 244) : Color.FromRgb(240, 250, 245));
        FeedbackBorder.BorderBrush = new SolidColorBrush(
            isError ? Color.FromRgb(242, 198, 198) : Color.FromRgb(189, 232, 209));
        FeedbackBorder.Visibility = Visibility.Visible;
    }

    private Brush ResolveBrush(string resourceKey, Color fallbackColor)
    {
        return TryFindResource(resourceKey) as Brush ?? new SolidColorBrush(fallbackColor);
    }

    private void HideFeedback()
    {
        FeedbackBorder.Visibility = Visibility.Collapsed;
        FeedbackText.Text = string.Empty;
    }

    private static bool TryDescribeEffectiveOptions(
        AliyunBailianOptions options,
        out string summary)
    {
        summary = string.Empty;
        try
        {
            options.Validate();
            var resolved = AliyunBailianEndpoint.Resolve(
                options.Endpoint,
                options.WorkspaceId,
                options.Region);
            summary = resolved.SummaryDescription;
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
