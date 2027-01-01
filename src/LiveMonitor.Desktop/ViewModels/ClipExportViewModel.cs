using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using LiveMonitor.Core;
using LiveMonitor.Core.Interfaces;
using LiveMonitor.Core.Models;
using LiveMonitor.Media.Recording;

namespace LiveMonitor.Desktop.ViewModels;

/// <summary>
/// 剪辑台导出子视图模型与父视图模型的边界：读取当前视频/选区/边录边剪状态与编码器信息，
/// 写回安全区钳制后的选区与全局状态栏，并拿到导出器依赖。
/// </summary>
internal interface IClipExportHost
{
    string? CurrentVideoPath { get; }

    bool HasVideo { get; }

    TimeSpan InPoint { get; }

    TimeSpan OutPoint { get; }

    TimeSpan SelectionMinimum { get; }

    bool IsLiveSession { get; }

    TimeSpan SafeClipDuration { get; }

    IReadOnlyList<RecordedDanmakuItem>? DanmakuItems { get; }

    string? DanmakuPath { get; }

    string SourceVideoCodec { get; }

    IClipExporter Exporter { get; }

    string EncoderText { get; }

    void SetStatusText(string text);

    void SetSelection(TimeSpan start, TimeSpan end);
}

/// <summary>
/// 剪辑台「切片导出」面板子视图模型：导出模式、输出目录/文件名、导出队列与取消。
/// 从 <see cref="ClipStudioViewModel"/> 抽离，视频/选区/边录边剪状态经 <see cref="IClipExportHost"/> 读取；
/// 本类不引用 Avalonia 类型，可独立单测。
/// </summary>
public sealed partial class ClipExportViewModel : ObservableObject, IDisposable
{
    private const int MaxExportTasks = 6;

    private readonly IClipExportHost _host;
    private readonly IAppSettingsRepository _settings;

    private bool _disposed;
    private CancellationTokenSource? _exportCts;
    private ClipExportMode _exportMode = ClipExportMode.Both;
    private string _outputDirectory = string.Empty;
    private string _outputFileName = string.Empty;
    private bool _outputFileNameAuto = true;
    private bool _settingAutoOutputFileName;
    private bool _isExporting;

    internal ClipExportViewModel(IClipExportHost host, IAppSettingsRepository settings)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
    }

    /// <summary>由 View 注入：选择切片导出目录，返回绝对路径；null 表示取消。</summary>
    public Func<Task<string?>>? PickExportDirectoryAsync { get; set; }

    /// <summary>测试接缝：真正执行「打开输出目录」的动作；默认调用资源管理器打开目录。</summary>
    internal Action<string> OpenDirectory { get; set; } = OpenDirectoryInExplorer;

    public ObservableCollection<ClipExportTaskViewModel> ExportTasks { get; } = new();

    /// <summary>已探测到的编码器文案；只读转发宿主，编码器变化时由宿主调用 <see cref="NotifyEncoderTextChanged"/> 刷新绑定。</summary>
    public string EncoderText => _host.EncoderText;

    public string OutputDirectory
    {
        get => _outputDirectory;
        set
        {
            if (SetProperty(ref _outputDirectory, value))
            {
                NotifyAvailabilityChanged();
            }
        }
    }

    public string OutputFileName
    {
        get => _outputFileName;
        set
        {
            if (!SetProperty(ref _outputFileName, value))
            {
                return;
            }

            if (!_settingAutoOutputFileName)
            {
                // 用户手动改过文件名后，不再随选区自动覆盖。
                _outputFileNameAuto = false;
            }

            NotifyAvailabilityChanged();
        }
    }

    public bool IsCleanOnlyExport
    {
        get => _exportMode == ClipExportMode.CleanOnly;
        set => SetExportMode(ClipExportMode.CleanOnly, value);
    }

    public bool IsDanmakuOnlyExport
    {
        get => _exportMode == ClipExportMode.BurnedDanmaku;
        set => SetExportMode(ClipExportMode.BurnedDanmaku, value);
    }

    public bool IsBothExport
    {
        get => _exportMode == ClipExportMode.Both;
        set => SetExportMode(ClipExportMode.Both, value);
    }

    public ClipExportMode ExportMode => _exportMode;

    public bool IsExporting
    {
        get => _isExporting;
        private set
        {
            if (SetProperty(ref _isExporting, value))
            {
                NotifyAvailabilityChanged();
                OnPropertyChanged(nameof(ExportButtonText));
            }
        }
    }

    public string ExportButtonText => _isExporting ? ClipExportStatusText.ExportButtonBusy : ClipExportStatusText.ExportButtonIdle;

    public bool CanExport =>
        _host.HasVideo && !IsExporting
        && _host.OutPoint - _host.InPoint >= _host.SelectionMinimum
        && !string.IsNullOrWhiteSpace(_outputDirectory)
        && !string.IsNullOrWhiteSpace(_outputFileName);

    /// <summary>关键帧对齐误差提示（无损切割可能提前 1~3 秒）。</summary>
    public string KeyframeTip => ClipExportStatusText.KeyframeTip;

    /// <summary>由宿主在初始化时调用：按配置解析默认导出目录。</summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (_disposed)
        {
            return;
        }

        OutputDirectory = await ResolveDefaultOutputDirectoryAsync(ct).ConfigureAwait(true);
    }

    /// <summary>加载新视频后调用：按视频路径与选区强制生成默认文件名（原逻辑会覆盖用户手改值）。</summary>
    public void SetGeneratedOutputFileName(string videoPath, TimeSpan start, TimeSpan end)
    {
        SetAutoOutputFileName(ClipExportNamingLogic.BuildDefaultOutputName(videoPath, start, end));
    }

    /// <summary>选区变化后调用：仅在用户未手改文件名时按选区刷新默认文件名。</summary>
    public void UpdateGeneratedOutputFileName(string videoPath, TimeSpan start, TimeSpan end)
    {
        if (!_outputFileNameAuto)
        {
            return;
        }

        SetAutoOutputFileName(ClipExportNamingLogic.BuildDefaultOutputName(videoPath, start, end));
    }

    /// <summary>宿主编码器文案变化后调用：刷新「编码器」只读绑定的显示。</summary>
    public void NotifyEncoderTextChanged() => OnPropertyChanged(nameof(EncoderText));

    /// <summary>宿主的视频/选区/边录边剪状态变化后调用：刷新导出按钮可用性。</summary>
    public void NotifyAvailabilityChanged() => OnPropertyChanged(nameof(CanExport));

    [RelayCommand]
    private async Task ExportAsync()
    {
        var videoPath = _host.CurrentVideoPath;
        // 边录边剪且安全缓冲尚未成型（已录不足 5 秒）：优先提示安全缓冲生成中，避免误报缺少入出点。
        var safeClipDuration = _host.SafeClipDuration;
        if (_host.HasVideo && _host.IsLiveSession && safeClipDuration <= TimeSpan.Zero)
        {
            _host.SetStatusText(ClipExportStatusText.SafetyBufferBuilding);
            return;
        }

        if (!CanExport || videoPath is null)
        {
            _host.SetStatusText(ClipExportStatusText.MissingInputs);
            return;
        }

        // 边录边剪：录制结束前保留 5 秒安全缓冲，导出终点自动钳制到安全截止时间。
        if (_host.IsLiveSession && safeClipDuration > TimeSpan.Zero)
        {
            if (_host.InPoint >= safeClipDuration)
            {
                _host.SetStatusText(ClipExportStatusText.InPointBeyondSafeRange);
                return;
            }

            if (_host.OutPoint > safeClipDuration)
            {
                _host.SetSelection(_host.InPoint, safeClipDuration);
                _host.SetStatusText(ClipExportStatusText.SafetyBufferReserved);
            }
        }

        var danmakuItems = _host.DanmakuItems;
        var request = new ClipExportRequest(
            videoPath,
            danmakuItems is { Count: > 0 } ? _host.DanmakuPath : null,
            _outputDirectory,
            ClipExportNamingLogic.SanitizeFileName(_outputFileName, DateTimeOffset.Now),
            _host.InPoint,
            _host.OutPoint,
            _exportMode);

        var task = new ClipExportTaskViewModel(request, danmakuItems, _host.SourceVideoCodec, _host.Exporter);
        ExportTasks.Insert(0, task);
        while (ExportTasks.Count > MaxExportTasks)
        {
            ExportTasks.RemoveAt(ExportTasks.Count - 1);
        }

        IsExporting = true;
        _exportCts?.Dispose();
        _exportCts = new CancellationTokenSource();
        _host.SetStatusText(ClipExportStatusText.Started(task.RangeText, task.ModeText));
        try
        {
            await task.RunAsync(_exportCts.Token).ConfigureAwait(true);
        }
        finally
        {
            IsExporting = false;
        }

        _host.SetStatusText(task.IsCompleted
            ? ClipExportStatusText.Completed(task.OutputText)
            : task.IsCanceled
                ? ClipExportStatusText.Canceled
                : ClipExportStatusText.Failed(task.ErrorMessage));
    }

    [RelayCommand]
    private void CancelExport() => CancelCurrentExport();

    public void CancelCurrentExport()
    {
        if (_exportCts is null || !_isExporting)
        {
            return;
        }

        _host.SetStatusText(ClipExportStatusText.Canceling);
        try
        {
            _exportCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    [RelayCommand]
    private async Task PickOutputDirectoryAsync()
    {
        if (PickExportDirectoryAsync is null)
        {
            _host.SetStatusText(ClipExportStatusText.DirectoryPickerMissing);
            return;
        }

        try
        {
            var directory = await PickExportDirectoryAsync().ConfigureAwait(true);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                OutputDirectory = directory;
            }
        }
        catch (Exception ex)
        {
            _host.SetStatusText(ClipExportStatusText.PickDirectoryFailed(ex.Message));
        }
    }

    [RelayCommand]
    private void OpenOutputDirectory()
    {
        if (string.IsNullOrWhiteSpace(_outputDirectory) || !Directory.Exists(_outputDirectory))
        {
            _host.SetStatusText(ClipExportStatusText.OutputDirectoryMissing);
            return;
        }

        try
        {
            OpenDirectory(_outputDirectory);
        }
        catch (Exception ex)
        {
            _host.SetStatusText(ClipExportStatusText.OpenDirectoryFailed(ex.Message, _outputDirectory));
        }
    }

    private async Task<string> ResolveDefaultOutputDirectoryAsync(CancellationToken ct)
    {
        var configured = await _settings
            .GetAsync(AppSettingKeys.RecordingDefaultDirectory, ct)
            .ConfigureAwait(true);
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Environment.ExpandEnvironmentVariables(configured.Trim());
        }

        return RecordingManager.DefaultDirectory;
    }

    private void SetExportMode(ClipExportMode mode, bool isChecked)
    {
        if (!isChecked || _exportMode == mode)
        {
            return;
        }

        _exportMode = mode;
        OnPropertyChanged(nameof(IsCleanOnlyExport));
        OnPropertyChanged(nameof(IsDanmakuOnlyExport));
        OnPropertyChanged(nameof(IsBothExport));
    }

    /// <summary>自动填充输出文件名；用户手动改过文件名后由 setter 关闭自动覆盖。</summary>
    private void SetAutoOutputFileName(string name)
    {
        _settingAutoOutputFileName = true;
        try
        {
            OutputFileName = name;
        }
        finally
        {
            _settingAutoOutputFileName = false;
        }

        _outputFileNameAuto = true;
    }

    private static void OpenDirectoryInExplorer(string directory)
    {
        Process.Start(new ProcessStartInfo
        {
            FileName = "explorer.exe",
            Arguments = $"\"{directory}\"",
            UseShellExecute = true
        });
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _exportCts?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        _exportCts?.Dispose();
        _exportCts = null;
        ExportTasks.Clear();
    }
}
