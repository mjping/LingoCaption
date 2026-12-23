using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LingoCaption.Models;
using LingoCaption.Services;
using Microsoft.Win32;

namespace LingoCaption;

public partial class VideoSummaryView : UserControl
{
    private static readonly HashSet<string> SupportedVideoExtensions = new(
        [".mp4", ".mkv", ".webm", ".mov", ".avi", ".wmv", ".flv", ".mpeg", ".mpg", ".m4v"],
        StringComparer.OrdinalIgnoreCase);
    private static readonly IReadOnlyList<SamplingPresetChoice> SamplingPresets =
    [
        new(
            VideoFrameSamplingPreset.Fast,
            "快速",
            "更少画面 · 最多 18 张/10 分钟",
            "更少画面、处理更快，适合静态内容或快速预览。"),
        new(
            VideoFrameSamplingPreset.Balanced,
            "均衡（推荐）",
            "兼顾覆盖 · 最多 36 张/10 分钟",
            "在画面覆盖与处理成本之间平衡，适合大多数视频。"),
        new(
            VideoFrameSamplingPreset.Detailed,
            "精细",
            "更多变化 · 最多 60 张/10 分钟",
            "保留更多变化画面，适合课件、屏幕操作和快剪内容。")
    ];

    private VideoSummaryWorkflowController? _controller;
    private VideoSummaryRequest? _request;
    private VideoSummaryResult? _result;
    private string? _configurationError;
    private string _outputDirectory = AppSettings.DefaultSummaryOutputDirectory;
    private bool _externalBusy;

    public VideoSummaryView()
    {
        InitializeComponent();
        SamplingPresetBox.ItemsSource = SamplingPresets;
        SamplingPresetBox.SelectedValue = DefaultSamplingPreset;
        UpdateSamplingPresetDescription();
        SetOutputDirectory(_outputDirectory);
    }

    public event EventHandler? RunningStateChanged;
    public event EventHandler? OutputDirectoryChanged;

    public bool IsRunning => _controller?.IsRunning == true;
    public string OutputDirectory => _outputDirectory;
    internal static VideoFrameSamplingPreset DefaultSamplingPreset
        => VideoFrameSamplingPreset.Balanced;

    public void SetOutputDirectory(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _outputDirectory = Path.GetFullPath(directory);
        SaveDirectoryText.Text = _outputDirectory;
        SaveDirectoryText.ToolTip = _outputDirectory;
        ApplyButtonState();
    }

    public void AttachController(VideoSummaryWorkflowController controller)
    {
        ArgumentNullException.ThrowIfNull(controller);
        if (_controller is not null)
        {
            throw new InvalidOperationException("视频总结控制器已连接。");
        }

        _controller = controller;
        _controller.ProgressChanged += Controller_ProgressChanged;
        _controller.StateChanged += Controller_StateChanged;
        ApplyButtonState();
    }

    public void DetachController()
    {
        if (_controller is null)
        {
            return;
        }

        _controller.ProgressChanged -= Controller_ProgressChanged;
        _controller.StateChanged -= Controller_StateChanged;
        _controller = null;
    }

    public void SetExternalBusy(bool isBusy)
    {
        _externalBusy = isBusy;
        ApplyButtonState();
    }

    public void SetConfigurationError(string? message)
    {
        _configurationError = message;
    }

    private void SelectVideoButton_Click(object sender, RoutedEventArgs e)
    {
        var openDialog = new OpenFileDialog
        {
            Title = "选择需要总结的视频",
            CheckFileExists = true,
            Multiselect = false,
            Filter = "视频文件|*.mp4;*.mkv;*.webm;*.mov;*.avi;*.wmv;*.flv;*.mpeg;*.mpg;*.m4v|所有文件|*.*"
        };
        if (openDialog.ShowDialog(Window.GetWindow(this)) != true)
        {
            return;
        }

        SelectVideo(openDialog.FileName);
    }

    private void VideoDropTarget_PreviewDragEnter(object sender, DragEventArgs e)
    {
        UpdateDropVisual(e);
    }

    private void VideoDropTarget_PreviewDragOver(object sender, DragEventArgs e)
    {
        UpdateDropVisual(e);
    }

    private void VideoDropTarget_PreviewDragLeave(object sender, DragEventArgs e)
    {
        DropHintBorder.Visibility = Visibility.Collapsed;
        e.Handled = true;
    }

    private void VideoDropTarget_PreviewDrop(object sender, DragEventArgs e)
    {
        DropHintBorder.Visibility = Visibility.Collapsed;
        e.Handled = true;
        if (!TryGetDroppedVideo(e.Data, out var videoPath, out var errorMessage))
        {
            MessageBox.Show(
                errorMessage,
                "无法拖入视频",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        SelectVideo(videoPath);
    }

    private void UpdateDropVisual(DragEventArgs e)
    {
        var canDrop = TryGetDroppedVideo(e.Data, out _, out var errorMessage);
        e.Effects = canDrop ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        DropHintBorder.Visibility = Visibility.Visible;
        DropHintBorder.BorderBrush = (Brush)FindResource(canDrop ? "PrimaryBrush" : "DangerBrush");
        DropHintBorder.Background = canDrop
            ? (Brush)FindResource("PrimarySoftBrush")
            : new SolidColorBrush(Color.FromRgb(255, 244, 244));
        DropHintText.Text = canDrop ? "松开以选择该视频" : errorMessage;
    }

    private bool TryGetDroppedVideo(
        IDataObject data,
        out string videoPath,
        out string errorMessage)
    {
        videoPath = string.Empty;
        if (IsRunning || _externalBusy)
        {
            errorMessage = "当前有任务正在运行，暂时不能更换视频。";
            return false;
        }

        if (!data.GetDataPresent(DataFormats.FileDrop)
            || data.GetData(DataFormats.FileDrop) is not string[] paths)
        {
            errorMessage = "请拖入一个本地视频文件。";
            return false;
        }

        if (paths.Length != 1)
        {
            errorMessage = "一次只能拖入一个视频文件。";
            return false;
        }

        var path = paths[0];
        if (!File.Exists(path))
        {
            errorMessage = "请拖入文件，不能拖入文件夹。";
            return false;
        }

        if (!IsSupportedVideoExtension(path))
        {
            errorMessage = "不支持该文件类型，请使用 MP4、MKV、WebM、MOV、AVI、WMV、FLV、MPEG 或 M4V。";
            return false;
        }

        videoPath = path;
        errorMessage = string.Empty;
        return true;
    }

    internal static bool IsSupportedVideoExtension(string path)
    {
        return SupportedVideoExtensions.Contains(Path.GetExtension(path));
    }

    private void SelectVideo(string videoPath)
    {
        try
        {
            var fullPath = Path.GetFullPath(videoPath);
            if (!File.Exists(fullPath))
            {
                throw new FileNotFoundException("选择的视频文件不存在。", fullPath);
            }

            if (!IsSupportedVideoExtension(fullPath))
            {
                throw new InvalidOperationException(
                    "不支持该文件类型，请使用 MP4、MKV、WebM、MOV、AVI、WMV、FLV、MPEG 或 M4V。");
            }

            var outputPath = CreateAvailableOutputPath(fullPath);
            _request = new VideoSummaryRequest(fullPath, outputPath, GetSelectedSamplingPreset());
            _controller?.SetRequest(_request);
            _result = null;
            SelectedFileText.Text = Path.GetFileName(fullPath);
            SelectedFileText.ToolTip = fullPath;
            OutputPathText.Text = $"报告：{outputPath}";
            OutputPathText.ToolTip = outputPath;
            CompletedCard.Visibility = Visibility.Collapsed;
            TaskProgressBar.IsIndeterminate = false;
            TaskProgressBar.Value = 0;
            ProgressValueText.Text = string.Empty;
            ProgressMessageText.Text = "已就绪，开始后将提取音轨与关键帧并发送到百炼";
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "无法选择视频", MessageBoxButton.OK, MessageBoxImage.Warning);
        }

        ApplyButtonState();
    }

    private void SelectSaveDirectoryButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "选择视频总结文档保存位置",
            InitialDirectory = GetExistingDirectory(_outputDirectory),
            Multiselect = false
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
        {
            ChangeOutputDirectory(dialog.FolderName);
        }
    }

    private void UseDefaultSaveDirectoryButton_Click(object sender, RoutedEventArgs e)
    {
        ChangeOutputDirectory(AppSettings.DefaultSummaryOutputDirectory);
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (_controller is null || _request is null)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(_configurationError))
        {
            MessageBox.Show(
                _configurationError,
                "无法开始视频总结",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        try
        {
            CompletedCard.Visibility = Visibility.Collapsed;
            _result = await _controller.StartAsync();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "视频总结失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_controller is not null)
        {
            CancelButton.IsEnabled = false;
            await _controller.CancelAsync();
        }
    }

    private void RetryButton_Click(object sender, RoutedEventArgs e)
    {
        StartButton_Click(sender, e);
    }

    private void OpenReportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_result is not null)
        {
            OpenWithShell(_result.OutputPath);
        }
    }

    private void OpenFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var directory = _result is null ? null : Path.GetDirectoryName(_result.OutputPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            OpenWithShell(directory);
        }
    }

    private void SamplingPresetBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        UpdateSamplingPresetDescription();
        if (_request is null || IsRunning)
        {
            return;
        }

        _request = _request with { SamplingPreset = GetSelectedSamplingPreset() };
        _controller?.SetRequest(_request);
    }

    private void Controller_ProgressChanged(object? sender, VideoSummaryProgress progress)
    {
        Dispatcher.BeginInvoke(() =>
        {
            ProgressMessageText.Text = progress.Message;
            TaskProgressBar.IsIndeterminate = progress.Fraction is null;
            if (progress.Fraction is double fraction)
            {
                TaskProgressBar.Value = fraction;
                ProgressValueText.Text = $"{fraction:P0}";
            }
            else
            {
                ProgressValueText.Text = string.Empty;
            }
        });
    }

    private void Controller_StateChanged(object? sender, VideoSummaryStateChangedEventArgs state)
    {
        Dispatcher.BeginInvoke(() =>
        {
            StatusText.Text = state.Message;
            StatusDot.Fill = (Brush)FindResource(state.State switch
            {
                VideoSummaryWorkflowState.Completed => "SuccessBrush",
                VideoSummaryWorkflowState.Failed => "DangerBrush",
                VideoSummaryWorkflowState.Cancelled => "TextMutedBrush",
                VideoSummaryWorkflowState.Running => "PrimaryBrush",
                _ => "TextMutedBrush"
            });

            if (state.Result is not null)
            {
                _result = state.Result;
                CompletedPathText.Text = state.Result.OutputPath;
                CompletedPathText.ToolTip = state.Result.OutputPath;
                CompletedSummaryText.Text =
                    $"已分析 {state.Result.AnalyzedFrameCount} 张关键帧，报告保留 {state.Result.EmbeddedFrameCount} 张代表画面";
                CompletedCard.Visibility = Visibility.Visible;
            }

            if (state.State is VideoSummaryWorkflowState.Failed or VideoSummaryWorkflowState.Cancelled)
            {
                TaskProgressBar.IsIndeterminate = false;
                ProgressValueText.Text = string.Empty;
                ProgressMessageText.Text = state.Message;
            }

            ApplyButtonState();
            RunningStateChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    private void ApplyButtonState()
    {
        var isRunning = IsRunning;
        SelectVideoButton.IsEnabled = !isRunning && !_externalBusy;
        SelectSaveDirectoryButton.IsEnabled = !isRunning && !_externalBusy;
        SamplingPresetBox.IsEnabled = !isRunning && !_externalBusy;
        UseDefaultSaveDirectoryButton.IsEnabled = !isRunning
            && !_externalBusy
            && !string.Equals(
                Path.TrimEndingDirectorySeparator(_outputDirectory),
                Path.TrimEndingDirectorySeparator(AppSettings.DefaultSummaryOutputDirectory),
                StringComparison.OrdinalIgnoreCase);
        StartButton.IsEnabled = _request is not null && !isRunning && !_externalBusy;
        CancelButton.IsEnabled = isRunning;
    }

    private VideoFrameSamplingPreset GetSelectedSamplingPreset()
    {
        return SamplingPresetBox.SelectedValue is VideoFrameSamplingPreset preset
            ? preset
            : DefaultSamplingPreset;
    }

    private void UpdateSamplingPresetDescription()
    {
        SamplingPresetDescriptionText.Text = SamplingPresetBox.SelectedItem
            is SamplingPresetChoice choice
                ? choice.Description
                : SamplingPresets[1].Description;
    }

    private void ChangeOutputDirectory(string directory)
    {
        try
        {
            SetOutputDirectory(directory);
            if (_request is not null)
            {
                var outputPath = CreateAvailableOutputPath(_request.InputPath);
                _request = _request with { OutputPath = outputPath };
                _controller?.SetRequest(_request);
                OutputPathText.Text = $"报告：{outputPath}";
                OutputPathText.ToolTip = outputPath;
            }

            OutputDirectoryChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "无法更改保存位置", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private string CreateAvailableOutputPath(string inputPath)
    {
        var baseName = $"{Path.GetFileNameWithoutExtension(inputPath)}-总结";
        var outputPath = Path.Combine(_outputDirectory, $"{baseName}.md");
        for (var copyNumber = 2; OutputPackageExists(outputPath); copyNumber++)
        {
            outputPath = Path.Combine(_outputDirectory, $"{baseName} ({copyNumber}).md");
        }

        return outputPath;
    }

    private static bool OutputPackageExists(string outputPath)
    {
        var directory = Path.GetDirectoryName(outputPath) ?? string.Empty;
        var assetsDirectory = Path.Combine(
            directory,
            $"{Path.GetFileNameWithoutExtension(outputPath)}.assets");
        return File.Exists(outputPath) || Directory.Exists(assetsDirectory);
    }

    private static string GetExistingDirectory(string directory)
    {
        var current = directory;
        while (!string.IsNullOrWhiteSpace(current) && !Directory.Exists(current))
        {
            current = Path.GetDirectoryName(current);
        }

        return string.IsNullOrWhiteSpace(current)
            ? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
            : current;
    }

    private static void OpenWithShell(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "无法打开文件", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private sealed record SamplingPresetChoice(
        VideoFrameSamplingPreset Preset,
        string DisplayName,
        string ChoiceSummary,
        string Description);
}
