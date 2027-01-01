using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Dock.Model.Controls;
using Dock.Model.Core;
using Dock.Model.Mvvm.Controls;
using Dock.Serializer.SystemTextJson;
using LiveMonitor.Core;
using LiveMonitor.Core.Entities;
using LiveMonitor.Core.Enums;
using LiveMonitor.Core.Interfaces;
using LiveMonitor.Core.Models;
using LiveMonitor.Danmaku;
using LiveMonitor.Desktop.Player;
using LiveMonitor.Desktop.Services;
using LiveMonitor.Platforms.CustomStream;

namespace LiveMonitor.Desktop.ViewModels;

/// <summary>
/// Step 6 主窗口：左侧主库、方案工具栏、Dock 工作区。
/// 所有仓储调用都走 AppServices，ViewModel 不直接接触 SQLite。
/// </summary>
public sealed partial class MainWindowViewModel : ObservableObject, IDisposable, IRoomCatalogHost, IWorkspaceLayoutProfileHost
{
    private readonly AppServices _services;
    private readonly WorkspacePlayerManager _players;
    private readonly WorkspaceDockBuilder _dockBuilder = new();
    private readonly DockSerializer _serializer = new();

    /// <summary>主副屏布局最外层水平 Dock 的 Id，用来区分「网格 → 主副屏」这类 PaneId 相同的拓扑变化。</summary>
    private const string HeroDockId = "workspace-hero";

    /// <summary>恢复比例后触发，让视图把模型 Proportion 重新同步到可见的 ContentPresenter。</summary>
    public event EventHandler? ProportionsRestored;

    private IRootDock? _layout;
    private string _toastText = string.Empty;
    private bool _isToastVisible;
    private CancellationTokenSource? _toastCts;
    private bool _initialized;
    private bool _disposed;
    private int _gridRows = 2;
    private int _gridColumns = 2;
    private bool _isCustomLayout;
    private bool _isHeroLayout;
    private string? _customLayoutSnapshotJson;
    private List<LayoutSlot>? _customLayoutSnapshotSlots;
    private bool _customLayoutSnapshotDirty;
    private bool _canRestoreCustomLayout;
    private bool _suppressLayoutTracking;
    private bool _layoutTrackingArmed;
    private IRootDock? _trackedLayout;
    private double _workspaceAspect = 16.0 / 9.0;
    // 按窗格实例记录，不能用 PaneId：重建布局会复用 pane-1/pane-2，旧 ID 会挡住新实例的事件订阅。
    private readonly HashSet<RoomTileViewModel> _wiredTiles = new(ReferenceEqualityComparer.Instance);
    private RoomTileViewModel? _focusedTile;
    private MpvPlayerView? _focusPlayer;
    private IWorkspacePlayer? _activeFocusPlayer;
    private CancellationTokenSource? _focusCts;
    private CancellationTokenSource? _focusReloadCts;
    private CancellationTokenSource? _focusResumeCts;
    private EventHandler? _focusReloadHandler;
    private DateTimeOffset? _focusEnteredAt;
    private Dictionary<string, bool>? _focusMuteSnapshot;
    private Dictionary<string, FocusBackgroundSnapshot>? _focusPauseSnapshot;
    private readonly Dictionary<string, PendingFocusResumeState> _pendingFocusResumes = new(StringComparer.Ordinal);
    private Dictionary<Guid, bool>? _masterMuteSnapshot;
    private bool? _masterMuteFocusWasMuted;
    private bool _isMasterMuted;
    private DispatcherTimer? _healthTimer;
    private DispatcherTimer? _focusHintTimer;
    private bool _isFocusHintVisible;

    // V0.6：侧栏主播开播状态独立轮询。工作区只覆盖当前打开的房间，
    // 未放入工作区的房间也要能显示直播/未开播，不能一直停在「状态未知」。
    // 计时器（Avalonia DispatcherTimer）留在窗口层，查询/缓存/应用由 RoomCatalog 子 VM 负责。
    private DispatcherTimer? _roomStatusTimer;
    private static readonly TimeSpan RoomStatusPollInterval = TimeSpan.FromSeconds(60);

    /// <summary>V0.3：true 表示顶栏切到「录制中心」视图；监控工作区仍保留在视觉树中。</summary>
    [ObservableProperty]
    private bool _isRecordingCenterVisible;

    /// <summary>底部状态栏只读子视图模型；主 VM 在指标 / 健康 / 工作区计数更新处写入，并向窗口转发变更。</summary>
    public SystemStatusBarViewModel SystemStatus { get; } = new();

    /// <summary>左侧直播间主库子视图模型；主 VM 把房间集合/筛选/增删交给它，并转发属性变更。</summary>
    public RoomCatalogViewModel RoomCatalog { get; }

    /// <summary>顶部布局方案子视图模型；主 VM 把 Profiles/保存/切换交给它，并转发属性变更。</summary>
    public WorkspaceLayoutProfileViewModel LayoutProfiles { get; }

    /// <summary>右侧高能事件面板只读子视图模型；主 VM 在事件入库 / 回填 / 清空处写入。</summary>
    public HighlightFeedViewModel HighlightFeed { get; } = new();

    // V0.2 弹幕：订阅所有权放在 ViewModel（不挂视觉树），每个窗格一条引用计数句柄。
    // 同一 (平台, 房间) 由 DanmakuManager 去重，焦点浮层不额外订阅。
    private readonly Dictionary<RoomTileViewModel, DanmakuSubscription> _danmakuHandles =
        new(ReferenceEqualityComparer.Instance);
    private bool _danmakuMasterEnabled = true;
    private bool _danmakuStickersEnabled = true;
    private bool _danmakuEmoteImagesEnabled = true;
    private bool _danmakuReady;

    private sealed record DanmakuSubscription(DanmakuSessionHandle Handle, PlatformType Platform, string RoomId);

    private sealed record TilePlaybackSnapshot(RoomStatus? Status, string StateText, string DetailText);

    private sealed record TileAudioSnapshot(bool Muted, int Volume);

    private sealed record FocusBackgroundSnapshot(bool WasPaused, bool WasPlaying);

    private sealed record PendingFocusResumeState(FocusBackgroundSnapshot Snapshot, DateTimeOffset EnteredAt);

    public MainWindowViewModel(AppServices services)
    {
        _services = services;
        _players = new WorkspacePlayerManager(
            services,
            () => WorkspacePlayerFactory?.Invoke() ?? new MpvPlayerView(),
            () => new GpuLoadSnapshot(SystemStatus.Metrics.GpuUtilization, SystemStatus.Metrics.GpuDecoder));
        _players.PlayerBecamePlaying = OnWorkspacePlayerBecamePlaying;
        RoomCatalog = new RoomCatalogViewModel(services.Rooms, services.Platforms, services.Credentials, this);
        LayoutProfiles = new WorkspaceLayoutProfileViewModel(services.Profiles, CreateDefaultProfileLayoutJson, this);

        // 四个子视图模型对外只读；主 VM 订阅其变更并转发为窗口级 PropertyChanged，
        // 使既有绑定、代码后置与测试无需改动。转发在子 VM 的原始线程（UI 线程）同步完成。
        SystemStatus.PropertyChanged += OnSystemStatusPropertyChanged;
        HighlightFeed.PropertyChanged += OnHighlightFeedPropertyChanged;
        RoomCatalog.PropertyChanged += OnRoomCatalogPropertyChanged;
        LayoutProfiles.PropertyChanged += OnLayoutProfilesPropertyChanged;
        SystemStatus.UpdateWorkspaceSummary(
            RoomCatalog.Rooms.Count,
            IsHeroLayout,
            WorkspaceLayoutCoordinator.CountOccupiedPanes(Layout),
            GridRows,
            GridColumns);
    }

    private void OnSystemStatusPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 状态栏子 VM 的属性名与主 VM 转发属性同名，直接按名转发。
        OnPropertyChanged(e.PropertyName);
    }

    private void OnHighlightFeedPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(HighlightFeedViewModel.IsEmpty):
                OnPropertyChanged(nameof(IsHighlightEventsEmpty));
                break;
            case nameof(HighlightFeedViewModel.IsVisible):
                OnPropertyChanged(nameof(IsHighlightPanelVisible));
                break;
        }
    }

    private void OnRoomCatalogPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 主库子 VM 的属性名与主 VM 转发属性同名（SearchText/GroupFilter），直接按名转发，
        // 让代码后置的分组胶囊刷新与既有绑定继续生效。
        OnPropertyChanged(e.PropertyName);
    }

    private void OnLayoutProfilesPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        // 方案子 VM 的 SelectedProfile / IsDirty 由主 VM 同名转发，顶栏脏点与方案框继续绑定主 VM。
        OnPropertyChanged(e.PropertyName);
    }

    // 主库目录 / 布局方案两个子 VM 对外只暴露稳定集合实例，主 VM 只做属性转发，
    // 既有绑定路径、代码后置与测试保持原样。
    public ObservableCollection<RoomListItemViewModel> Rooms => RoomCatalog.Rooms;

    public ObservableCollection<RoomListItemViewModel> FilteredRooms => RoomCatalog.FilteredRooms;

    /// <summary>侧栏分组 pills，第一项固定为「全部」，其余按现有房间的分组动态生成。</summary>
    public ObservableCollection<string> Groups => RoomCatalog.Groups;

    public ObservableCollection<LayoutProfile> Profiles => LayoutProfiles.Profiles;

    public LayoutProfile? SelectedProfile
    {
        get => LayoutProfiles.SelectedProfile;
        set => LayoutProfiles.SelectedProfile = value;
    }

    /// <summary>由 View 注入：脏方案切换时弹「保存并切换/放弃修改/取消」。</summary>
    public Func<Task<ProfileSwitchChoice>>? ConfirmProfileSwitchAsync
    {
        get => LayoutProfiles.ConfirmProfileSwitchAsync;
        set => LayoutProfiles.ConfirmProfileSwitchAsync = value;
    }

    /// <summary>由 View 注入：删除历史录像前弹确认窗，返回 true 表示确认删除。</summary>
    public Func<RecordingHistoryItemViewModel, Task<bool>>? ConfirmRecordingDeleteAsync { get; set; }

    /// <summary>由 View 注入：选择录像保存目录，返回绝对路径；null 表示用户取消。</summary>
    public Func<Task<string?>>? PickRecordingDirectoryAsync { get; set; }

    /// <summary>V0.3 录制中心 ViewModel（懒创建，视图与窗口生命周期内常驻）。</summary>
    public RecordingCenterViewModel RecordingCenter => _recordingCenter ??= CreateRecordingCenter();

    private RecordingCenterViewModel? _recordingCenter;

    private RecordingCenterViewModel CreateRecordingCenter()
    {
        var center = new RecordingCenterViewModel(
            _services.Rooms,
            _services.RecordingTargets,
            _services.RecordingSessions,
            _services.Settings,
            _services.Recordings);

        center.ConfirmDeleteAsync = item =>
            ConfirmRecordingDeleteAsync?.Invoke(item) ?? Task.FromResult(false);
        center.PickDirectoryAsync = () =>
            PickRecordingDirectoryAsync?.Invoke() ?? Task.FromResult<string?>(null);
        center.OpenClipStudioAsync = OpenClipStudioAsync;
        center.TryGetLiveStatus = RoomCatalog.TryGetLiveStatus;
        return center;
    }

    /// <summary>V0.4：true 表示顶栏切到「剪辑台」视图；监控工作区与录制中心保留在视觉树中。</summary>
    [ObservableProperty]
    private bool _isClipStudioVisible;

    /// <summary>V0.4 剪辑台 ViewModel（懒创建：首次进入剪辑台时才构造播放器/导出面板）。</summary>
    public ClipStudioViewModel ClipStudio => _clipStudio ??= CreateClipStudio();

    private ClipStudioViewModel? _clipStudio;

    /// <summary>由 View 注入：剪辑台选择本地视频文件，返回绝对路径；null 表示取消。</summary>
    public Func<Task<string?>>? PickClipVideoFileAsync { get; set; }

    /// <summary>由 View 注入：剪辑台选择导出目录，返回绝对路径；null 表示取消。</summary>
    public Func<Task<string?>>? PickClipExportDirectoryAsync { get; set; }

    private ClipStudioViewModel CreateClipStudio()
    {
        var studio = new ClipStudioViewModel(
            _services.RecordingSessions,
            _services.HighlightEvents,
            _services.Settings,
            _services.VideoProbe,
            _services.Waveforms,
            _services.Encoders,
            _services.Clips,
            _services.Recordings,
            _services.LiveWaveforms,
            _services.Asr);
        studio.PickVideoFileAsync = () =>
            PickClipVideoFileAsync?.Invoke() ?? Task.FromResult<string?>(null);
        studio.PickExportDirectoryAsync = () =>
            PickClipExportDirectoryAsync?.Invoke() ?? Task.FromResult<string?>(null);
        return studio;
    }

    public IRootDock? Layout
    {
        get => _layout;
        private set
        {
            if (SetProperty(ref _layout, value))
            {
                WorkspaceTilesChanged?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    public string SearchText
    {
        get => RoomCatalog.SearchText;
        set => RoomCatalog.SearchText = value;
    }

    public string GroupFilter
    {
        get => RoomCatalog.GroupFilter;
        set => RoomCatalog.GroupFilter = value;
    }

    /// <summary>解码健康摘要文案（顶栏健康胶囊与状态栏共用 SystemStatus 的数据）。</summary>
    public string HealthText => SystemStatus.HealthText;

    public bool IsHealthWarning => SystemStatus.IsHealthWarning;

    /// <summary>V0.2：由 DanmakuManager 推送的累计被拦截用户数。</summary>
    public string UnicycleBlockedText => SystemStatus.UnicycleBlockedText;

    public string StatusText
    {
        get => SystemStatus.StatusText;
        private set
        {
            if (SystemStatus.UpdateStatusText(value))
            {
                ShowToast(value);
            }
        }
    }

    /// <summary>右下角非阻塞 Toast 文案，随 StatusText 一起更新（第 4 轮：替代打断式状态提示）。</summary>
    public string ToastText
    {
        get => _toastText;
        private set => SetProperty(ref _toastText, value);
    }

    public bool IsToastVisible
    {
        get => _isToastVisible;
        private set => SetProperty(ref _isToastVisible, value);
    }

    /// <summary>显示 2.5 秒后自动消失的右下角 Toast；新消息会顶掉旧的。</summary>
    private void ShowToast(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        ToastText = message.Trim();
        IsToastVisible = true;

        _toastCts?.Cancel();
        var cts = new CancellationTokenSource();
        _toastCts = cts;
        _ = HideToastAfterDelayAsync(cts);
    }

    private async Task HideToastAfterDelayAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(2.5), cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (_disposed || cts.IsCancellationRequested)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && ReferenceEquals(_toastCts, cts))
            {
                IsToastVisible = false;
            }
        });
    }

    public bool IsDirty => LayoutProfiles.IsDirty;

    public int GridRows
    {
        get => _gridRows;
        private set => SetProperty(ref _gridRows, value);
    }

    public int GridColumns
    {
        get => _gridColumns;
        private set => SetProperty(ref _gridColumns, value);
    }

    public bool IsCustomLayout
    {
        get => _isCustomLayout;
        private set
        {
            if (SetProperty(ref _isCustomLayout, value))
            {
                OnPropertyChanged(nameof(LayoutModeText));
            }
        }
    }

    public bool IsHeroLayout
    {
        get => _isHeroLayout;
        private set
        {
            if (SetProperty(ref _isHeroLayout, value))
            {
                OnPropertyChanged(nameof(LayoutModeText));
                NotifyWorkspaceSummaryChanged();
            }
        }
    }

    public string LayoutModeText =>
        WorkspaceLayoutCoordinator.FormatLayoutModeText(IsFreeformMode, IsHeroLayout, IsCustomLayout);

    /// <summary>点过一键自适应后，是否还能恢复上一次的自定义比例。</summary>
    public bool CanRestoreCustomLayout
    {
        get => _canRestoreCustomLayout;
        private set => SetProperty(ref _canRestoreCustomLayout, value);
    }

    // V0.7：自由画布模式。平铺 Dock 树继续作为「窗格槽位 + 焦点模式 + 录制」的底层模型，
    // 画布只负责渲染与归一化摆放；两者通过 Layout 与 FreeformLayoutDocument 同步。
    private bool _isFreeformMode;
    private FreeformLayoutDocument? _freeformDocument;

    public bool IsFreeformMode
    {
        get => _isFreeformMode;
        private set
        {
            if (SetProperty(ref _isFreeformMode, value))
            {
                OnPropertyChanged(nameof(LayoutModeText));
                OnPropertyChanged(nameof(FreeformModeButtonText));
                OnPropertyChanged(nameof(FreeformModeHint));
                OnPropertyChanged(nameof(ShowDockWorkspace));
                OnPropertyChanged(nameof(ShowFreeformCanvas));
            }
        }
    }

    /// <summary>自由布局模式下由画布承载窗格，Dock 宿主必须隐藏，避免同一播放器控件被两个宿主同时挂载。</summary>
    public bool ShowDockWorkspace => FullscreenRenderPolicy.ShouldShowDock(IsWorkspaceEmpty, IsFreeformMode, IsFocused);

    /// <summary>焦点全屏时自由画布同样隐藏，避免后台窗格与焦点浮层重复渲染。</summary>
    public bool ShowFreeformCanvas => FullscreenRenderPolicy.ShouldShowFreeform(IsFreeformMode, IsFocused);

    /// <summary>焦点全屏时不再向工作区窗格推送弹幕，避免后台叠层与焦点浮层抢合成器帧。</summary>
    internal bool ShouldPushDanmakuToTiles => FullscreenRenderPolicy.ShouldPushDanmakuToTiles(IsFocused);
    public string FreeformModeButtonText => MainWindowStatusText.FreeformModeLabel(IsFreeformMode);

    public string FreeformModeHint => MainWindowStatusText.FreeformModeHint(IsFreeformMode);

    public FreeformLayoutDocument? FreeformDocument => _freeformDocument;

    public IReadOnlyList<RoomTileViewModel> WorkspaceTiles =>
        WorkspaceDockBuilder.EnumerateTiles(Layout).ToList();

    /// <summary>工作区窗格集合变化（增删/方案切换/布局重建），供视图同步自由画布子项。</summary>
    public event EventHandler? WorkspaceTilesChanged;

    /// <summary>自由布局/自定义比例下窗格结构被模型层修改（例如移出房间），视图需重建宿主。</summary>
    public event EventHandler? LayoutStructureChanged;

    /// <summary>请求视图把自由布局文档应用到画布。</summary>
    public event EventHandler<FreeformLayoutDocument>? FreeformApplyRequested;

    /// <summary>手动通知窗格集合变化（模型层移出窗格后由 ViewModel 主动触发）。</summary>
    public void NotifyWorkspaceTilesChanged() => WorkspaceTilesChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>自由布局切换时先停掉旧播放器并解除绑定（旧控件不能再挂到新宿主上）。</summary>
    public void DetachWorkspacePlayers()
    {
        CancelPendingFocusResume(clearPendingStates: true);
        foreach (var tile in WorkspaceTiles.Where(tile => tile.HasRoom))
        {
            // 旧播放器已从视觉树摘除（调用方先 UpdateLayout 并等待布局完成），这里必须显式释放，
            // 否则 mpv 句柄会继续解码出声，重新起播后形成两个声音。
            var player = tile.PlayerView;
            _players.Stop(tile.PaneId);
            tile.PlayerView = null;
            player?.Dispose();
        }
    }

    /// <summary>在画布/Dock 窗格重新挂好之后并发创建并起播全部活跃房间（由 WorkspacePlayerManager._parseGate 控制解析并发上限）。</summary>
    public Task StartWorkspacePlayersAsync(CancellationToken ct = default)
        => StartTilesConcurrentlyAsync(WorkspaceTiles, ct);

    private Task StartTilesConcurrentlyAsync(IEnumerable<RoomTileViewModel> tiles, CancellationToken ct = default)
    {
        var targets = tiles.Where(tile => tile.HasRoom).ToList();
        if (targets.Count == 0)
        {
            return Task.CompletedTask;
        }

        // 先批量登记句柄：使每路在并发起播阶段就能看到完整的工作区路数下限，避免前几路先选高画质再二次重切。
        foreach (var tile in targets)
        {
            var player = _players.EnsurePlayer(tile);
            if (IsMasterMuted)
            {
                player.SetMute(true);
            }
        }

        var starts = new List<Task>(targets.Count);
        foreach (var tile in targets)
        {
            starts.Add(_players.StartAsync(tile, ct));
        }

        return Task.WhenAll(starts);
    }

    /// <summary>
    /// 由视图注入：把工作区宿主从自由画布切回平铺 Dock（清空画布、恢复 Dock 布局绑定、重新挂载前解绑播放器）。
    /// 宿主切换只能由视图完成，ViewModel 在执行平铺布局命令前通过此回调协调。
    /// </summary>
    public Func<Task>? LeaveFreeformHostAsync { get; set; }

    /// <summary>
    /// 由视图注入：切换方案直接进入自由布局前，先把宿主从 Dock 切到画布
    /// （保存 Dock 布局、拆树、等旧窗格视图释放、解绑播放器、清空并显示画布）。
    /// 方案加载在 ViewModel 内翻转模式，无法直接操作视图；不先切宿主会让同一个 MpvPlayerView
    /// 被 Dock 与画布两个 ContentPresenter 争用，下一次布局测量抛 already has a visual parent 并闪退。
    /// </summary>
    public Func<Task>? PrepareFreeformHostAsync { get; set; }

    /// <summary>
    /// 平铺布局命令（一键自适应/主副屏/恢复比例/切换平铺方案）执行前调用：
    /// 若当前在自由画布中，先让视图把宿主切回 Dock，再翻转模式。否则销毁仍挂在可见画布上的
    /// MpvPlayerView 会让原生渲染控件与视觉树不一致，导致闪退；而只改模式又会让新布局落在隐藏的 Dock 上，看起来没有效果。
    /// </summary>
    public async Task<bool> ExitFreeformForTiledLayoutAsync()
    {
        if (!IsFreeformMode)
        {
            return false;
        }

        if (LeaveFreeformHostAsync is { } leave)
        {
            await leave().ConfigureAwait(true);
        }

        IsFreeformMode = false;
        _freeformDocument = null;
        return true;
    }

    /// <summary>画布拖动/缩放/层级变化后由视图回写最新文档。</summary>
    public void UpdateFreeformDocument(FreeformLayoutDocument? document)
    {
        _freeformDocument = document;
        if (document is not null && IsFreeformMode)
        {
            LayoutProfiles.MarkDirty();
        }
    }

    /// <summary>切换自由画布模式。</summary>
    public void ToggleFreeformMode()
    {
        if (IsFreeformMode)
        {
            IsFreeformMode = false;
            StatusText = MainWindowStatusText.FreeformExited();
            return;
        }

        EnterFreeformMode(FreeformPreset.AutoFit);
    }

    /// <summary>进入自由布局并应用指定预设。</summary>
    public void ApplyFreeformPreset(FreeformPreset preset)
    {
        if (!IsFreeformMode)
        {
            EnterFreeformMode(preset);
            return;
        }

        var document = WorkspaceLayoutCoordinator.BuildFreeformDocument(WorkspaceTiles, preset, _workspaceAspect);
        _freeformDocument = document;
        FreeformApplyRequested?.Invoke(this, document);
        LayoutProfiles.MarkDirty();
        StatusText = MainWindowStatusText.FreeformPresetApplied(preset);
    }

    private void EnterFreeformMode(FreeformPreset preset)
    {
        if (WorkspaceTiles.Count == 0)
        {
            StatusText = MainWindowStatusText.WorkspaceEmptyHint();
            return;
        }

        IsFreeformMode = true;
        var document = WorkspaceLayoutCoordinator.BuildFreeformDocument(WorkspaceTiles, preset, _workspaceAspect);
        _freeformDocument = document;
        FreeformApplyRequested?.Invoke(this, document);
        LayoutProfiles.MarkDirty();
        StatusText = MainWindowStatusText.FreeformEntered(preset);
    }

    private string SerializeCurrentLayout(IRootDock layout) =>
        IsFreeformMode && _freeformDocument is not null
            ? _freeformDocument.Serialize()
            : SerializeLayout(layout);

    public bool IsFocused => _focusedTile is not null;

    public bool IsFocusHintVisible
    {
        get => _isFocusHintVisible;
        private set => SetProperty(ref _isFocusHintVisible, value);
    }

    /// <summary>内存 / GPU 指标（由视图在窗口打开时启动采样）。</summary>
    public SystemMetricsService Metrics => SystemStatus.Metrics;

    public bool IsMasterMuted
    {
        get => _isMasterMuted;
        private set
        {
            if (SetProperty(ref _isMasterMuted, value))
            {
                OnPropertyChanged(nameof(MasterMuteIcon));
                OnPropertyChanged(nameof(MasterMuteToolTip));
            }
        }
    }

    public string MasterMuteIcon => PlayerChromeLogic.MasterMuteIcon(IsMasterMuted);

    public string MasterMuteToolTip => PlayerChromeLogic.MasterMuteTip(IsMasterMuted);

    /// <summary>全屏浮层专用播放器；与窗格里的播放器互不复用，退出时释放。</summary>
    public MpvPlayerView? FocusPlayer
    {
        get => _focusPlayer;
        private set => SetProperty(ref _focusPlayer, value);
    }

    public string FocusedTitle => _focusedTile?.DisplayTitle ?? string.Empty;

    /// <summary>主库 / 工作区计数文案（数据在 SystemStatus 子 VM 中）。</summary>
    public string RoomCountText => SystemStatus.RoomCountText;

    /// <summary>工作区当前没有任何已绑定直播间的窗格（空状态引导用）。</summary>
    public bool IsWorkspaceEmpty => WorkspaceLayoutCoordinator.CountOccupiedPanes(Layout) == 0;

    /// <summary>布局/窗格变化后统一刷新状态栏文案与工作区空状态。</summary>
    private void NotifyWorkspaceSummaryChanged()
    {
        SystemStatus.UpdateWorkspaceSummary(
            Rooms.Count,
            IsHeroLayout,
            WorkspaceLayoutCoordinator.CountOccupiedPanes(Layout),
            GridRows,
            GridColumns);
        OnPropertyChanged(nameof(IsWorkspaceEmpty));
        OnPropertyChanged(nameof(ShowDockWorkspace));
        OnPropertyChanged(nameof(ShowFreeformCanvas));
    }

    /// <summary>高能事件面板是否展开；只影响主窗口叠加层，不写入方案 / Dock 布局。</summary>
    public bool IsHighlightPanelVisible
    {
        get => HighlightFeed.IsVisible;
        set => HighlightFeed.UpdateIsVisible(value);
    }

    /// <summary>高能事件流，最新的在最前面；内存里最多保留 200 条，完整历史在数据库。</summary>
    public ObservableCollection<HighlightEventItem> HighlightEvents => HighlightFeed.Items;

    public bool IsHighlightEventsEmpty => HighlightFeed.IsEmpty;

    /// <summary>更新状态栏「独轮车已拦」用户数（UI 线程或后台线程均可调用）。</summary>
    public void SetUnicycleBlockedUserCount(int count)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => SetUnicycleBlockedUserCount(count));
            return;
        }

        SystemStatus.UpdateUnicycleBlockedUserCount(count);
    }

    /// <summary>收一条高能事件并插入面板顶部（后台线程安全）。</summary>
    public void AddHighlightEvent(HighlightEvent highlightEvent)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => AddHighlightEvent(highlightEvent));
            return;
        }

        HighlightFeed.Insert(new HighlightEventItem(highlightEvent, ResolveRoomTitle(highlightEvent.RoomId)));
    }

    /// <summary>启动时从数据库回填最近的高能事件（调用方保证按时间倒序）。</summary>
    public void LoadHighlightEvents(IEnumerable<HighlightEvent> highlightEvents)
    {
        var items = highlightEvents
            .Select(highlightEvent => new HighlightEventItem(highlightEvent, ResolveRoomTitle(highlightEvent.RoomId)))
            .ToList();
        HighlightFeed.ReplaceAll(items);
    }

    public void ClearHighlightEvents() => HighlightFeed.Clear();

    private string? ResolveRoomTitle(string roomId) => RoomCatalog.ResolveRoomAlias(roomId);

    /// <summary>工作区实际宽高比，用于 Auto-Fit 计算最接近 16:9 的行列数。</summary>
    public void SetWorkspaceAspect(double width, double height)
    {
        if (width > 1 && height > 1)
        {
            _workspaceAspect = width / height;
        }
    }

    /// <summary>用户在工作区按下鼠标后，才把后续 Proportion 变化视为“拖拽分割线”。</summary>
    public void BeginCustomLayoutTracking()
    {
        _layoutTrackingArmed = true;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (_initialized)
        {
            return;
        }

        await RoomCatalog.ReloadRoomsAsync(ct).ConfigureAwait(true);
        await LayoutProfiles.InitializeAsync(ct).ConfigureAwait(true);

        _initialized = true;

        // 先初始化弹幕管理器，再加载方案：LoadProfileAsync 结束时会 SyncDanmakuSubscriptions，
        // 若管理器尚未 Initialize，Acquire 会抛 "请先 InitializeAsync"（启动报错窗口的根因）。
        await InitializeDanmakuAsync(ct).ConfigureAwait(true);

        await LayoutProfiles.LoadInitialProfileAsync(ct).ConfigureAwait(true);
        StartHealthMonitor();
        StartRoomStatusMonitor();
    }

    /// <summary>
    /// 初始化弹幕管理器：加载屏蔽词/高能参数，回填历史高能事件，并按当前工作区建立订阅。
    /// </summary>
    private async Task InitializeDanmakuAsync(CancellationToken ct)
    {
        await _services.Danmaku.InitializeAsync(ct).ConfigureAwait(true);
        _danmakuReady = true;

        // V0.3：录制引擎在弹幕初始化之后启动；失败只记录状态，不阻断主界面启动。
        try
        {
            await _services.Recordings.InitializeAsync(ct).ConfigureAwait(true);

            // 录制中心必须在初始化时订阅录制引擎事件并首次刷新；否则录制中的
            // 时长/码率/大小等实时指标不会更新（历史录像也只在打开视图时刷新）。
            await RecordingCenter.InitializeAsync(ct).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SetStatus(MainWindowStatusText.RecordingEngineInitFailed(ex.Message));
        }

        _services.Danmaku.HighlightTriggered += OnDanmakuHighlightTriggered;
        _services.Danmaku.UnicycleBlockedUserCountChanged += SetUnicycleBlockedUserCount;

        var recent = await _services.Danmaku
            .GetRecentHighlightEventsAsync(HighlightFeedViewModel.MaxItems, ct)
            .ConfigureAwait(true);
        LoadHighlightEvents(recent);
        await ApplyDanmakuMasterSettingAsync(ct).ConfigureAwait(true);
        SyncDanmakuSubscriptions();
    }

    /// <summary>顶栏切换：回到监控工作区；Dock、播放器与后台录制均保持运行。</summary>
    [RelayCommand]
    private void SwitchToWorkspace()
    {
        IsRecordingCenterVisible = false;
        IsClipStudioVisible = false;
        _clipStudio?.SuspendPlayback();
    }

    /// <summary>顶栏切换：进入录制中心并刷新直播间/历史录像列表。</summary>
    [RelayCommand]
    private async Task SwitchToRecordingCenterAsync()
    {
        IsClipStudioVisible = false;
        _clipStudio?.SuspendPlayback();
        IsRecordingCenterVisible = true;
        try
        {
            // 幂等：启动阶段通常已完成订阅；这里兜底，避免初始化失败后永远收不到实时进度。
            await RecordingCenter.InitializeAsync().ConfigureAwait(true);
            await RecordingCenter.RefreshAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SetStatus(MainWindowStatusText.RecordingCenterRefreshFailed(ex.Message));
        }
    }

    /// <summary>顶栏切换：进入剪辑台；首次进入时初始化并刷新录像列表。</summary>
    [RelayCommand]
    private async Task SwitchToClipStudioAsync()
    {
        IsRecordingCenterVisible = false;
        IsClipStudioVisible = true;
        try
        {
            var studio = ClipStudio;
            await studio.InitializeAsync().ConfigureAwait(true);
            await studio.RefreshSessionsAsync().ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            SetStatus(MainWindowStatusText.ClipStudioInitFailed(ex.Message));
        }
    }

    /// <summary>V0.4：录制中心「去剪辑」入口，加载指定录像场次并切到剪辑台。</summary>
    public async Task OpenClipStudioAsync(RecordingSession session)
    {
        IsRecordingCenterVisible = false;
        IsClipStudioVisible = true;
        try
        {
            var studio = ClipStudio;
            await studio.InitializeAsync().ConfigureAwait(true);
            await studio.RefreshSessionsAsync().ConfigureAwait(true);
            await studio.OpenSessionAsync(session).ConfigureAwait(true);
            SetStatus(MainWindowStatusText.ClipStudioEntered(session.RoomDisplayName));
        }
        catch (Exception ex)
        {
            SetStatus(MainWindowStatusText.ClipStudioOpenFailed(ex.Message));
        }
    }

    private void OnDanmakuHighlightTriggered(HighlightEvent highlightEvent) => AddHighlightEvent(highlightEvent);

    /// <summary>读取设置页的全局弹幕渲染总闸并立即应用（连接与高能统计不受影响）。</summary>
    public async Task ApplyDanmakuMasterSettingAsync(CancellationToken ct = default)
    {
        var raw = await _services.Settings
            .GetAsync(AppSettingKeys.DanmakuPreviewEnabled, ct)
            .ConfigureAwait(true);
        _danmakuMasterEnabled = DanmakuSubscriptionLogic.IsEnabledSetting(raw);

        var stickerRaw = await _services.Settings
            .GetAsync(AppSettingKeys.DanmakuStickerVisible, ct)
            .ConfigureAwait(true);
        _danmakuStickersEnabled = DanmakuSubscriptionLogic.IsEnabledSetting(stickerRaw);

        // 表情图片默认开启（用户反馈"[文本]看不出来"）：只有设置页显式保存 false 才关闭；只渲染静态帧。
        var emoteImagesRaw = await _services.Settings
            .GetAsync(AppSettingKeys.DanmakuEmoteImagesVisible, ct)
            .ConfigureAwait(true);
        _danmakuEmoteImagesEnabled = DanmakuSubscriptionLogic.IsEnabledSetting(emoteImagesRaw);

        ApplyDanmakuMasterEnabled();
    }

    private void ApplyDanmakuMasterEnabled()
    {
        if (Layout is not null)
        {
            foreach (var tile in WorkspaceDockBuilder.EnumerateTiles(Layout))
            {
                if (tile.PlayerView is { } player)
                {
                    player.DanmakuMasterEnabled = _danmakuMasterEnabled;
                    player.DanmakuStickersEnabled = _danmakuStickersEnabled;
                    player.DanmakuEmoteImagesEnabled = _danmakuEmoteImagesEnabled;
                }
            }
        }

        if ((_activeFocusPlayer ?? _focusPlayer) is { } focusPlayer)
        {
            focusPlayer.DanmakuMasterEnabled = _danmakuMasterEnabled;
            focusPlayer.DanmakuStickersEnabled = _danmakuStickersEnabled;
            focusPlayer.DanmakuEmoteImagesEnabled = _danmakuEmoteImagesEnabled;
        }
    }

    /// <summary>
    /// 让弹幕连接与工作区中的房间保持一致。订阅只跟「房间是否在工作区」绑定：
    /// 关弹幕（窗格开关/全局总闸）只停渲染，连接与高能统计继续。
    /// </summary>
    private void SyncDanmakuSubscriptions()
    {
        // _danmakuReady：DanmakuManager 尚未 InitializeAsync 时不能 Acquire（会抛
        // "请先 InitializeAsync"）。启动时先初始化管理器再加载方案，这里做双保险。
        if (!_initialized || !_danmakuReady || _disposed || Layout is null)
        {
            return;
        }

        ApplyDanmakuMasterEnabled();

        var activeTiles = WorkspaceDockBuilder.EnumerateTiles(Layout)
            .Where(tile => DanmakuSubscriptionLogic.IsSubscribeEligible(tile.HasRoom, tile.Platform, tile.RoomId))
            .ToList();
        var activeSet = new HashSet<RoomTileViewModel>(activeTiles, ReferenceEqualityComparer.Instance);

        foreach (var pair in _danmakuHandles.ToList())
        {
            if (DanmakuSubscriptionLogic.ShouldKeepSubscription(
                    activeSet.Contains(pair.Key),
                    pair.Key.Platform,
                    pair.Key.RoomId,
                    pair.Value.Platform,
                    pair.Value.RoomId))
            {
                continue;
            }

            pair.Value.Handle.Dispose();
            _danmakuHandles.Remove(pair.Key);
        }

        foreach (var tile in activeTiles)
        {
            if (_danmakuHandles.ContainsKey(tile))
            {
                continue;
            }

            DanmakuSessionHandle handle;
            try
            {
                handle = _services.Danmaku.Acquire(tile.Platform, tile.RoomId);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException)
            {
                // 管理器未初始化/已释放时不让整个方案加载失败：跳过该窗格，等待下次 Sync 重试。
                StatusText = MainWindowStatusText.DanmakuSubscribeFailed(ex.Message);
                continue;
            }

            var capturedTile = tile;
            handle.MessagesReceived += messages => OnDanmakuMessagesReceived(capturedTile, messages);
            _danmakuHandles[tile] = new DanmakuSubscription(handle, tile.Platform, tile.RoomId);
        }
    }

    private void OnDanmakuMessagesReceived(RoomTileViewModel tile, IReadOnlyList<DanmakuMessage> messages)
    {
        if (messages.Count == 0)
        {
            return;
        }

        if (Dispatcher.UIThread.CheckAccess())
        {
            DeliverDanmakuBatch(tile, messages);
        }
        else
        {
            Dispatcher.UIThread.Post(() => DeliverDanmakuBatch(tile, messages));
        }
    }

    internal void DeliverDanmakuBatch(RoomTileViewModel tile, IReadOnlyList<DanmakuMessage> messages)
    {
        if (_disposed || !_danmakuHandles.ContainsKey(tile))
        {
            return;
        }

        DispatchDanmaku(tile, messages);
    }

    /// <summary>把一批已过滤的弹幕分发给窗格与焦点浮层；焦点全屏时只推焦点浮层。</summary>
    internal void DispatchDanmaku(RoomTileViewModel tile, IReadOnlyList<DanmakuMessage> messages)
    {
        // 焦点全屏时工作区已隐藏，后台窗格不再渲染弹幕，避免与焦点浮层抢合成器帧。
        if (ShouldPushDanmakuToTiles)
        {
            tile.PlayerView?.PushDanmaku(messages);
        }

        if (ReferenceEquals(tile, _focusedTile))
        {
            (_activeFocusPlayer ?? _focusPlayer)?.PushDanmaku(messages);
        }
    }

    private void ReleaseDanmakuSubscriptions()
    {
        foreach (var subscription in _danmakuHandles.Values)
        {
            subscription.Handle.Dispose();
        }

        _danmakuHandles.Clear();
    }

    public Task<RoomListItemViewModel> AddRoomAsync(string url, string? groupTag = null, CancellationToken ct = default)
    {
        return RoomCatalog.AddRoomAsync(url, groupTag, ct);
    }

    /// <summary>
    /// 添加房间（V0.6-A：<paramref name="customStream"/> 为 true 时跳过平台识别，按自定义清流直链保存）。
    /// 清流使用 <c>cs_xxxxxxxx</c> 固定短 ID 作为 RoomId，真实地址存 RawUrl，换 Token 时只改 RawUrl 保留槽位。
    /// </summary>
    public Task<RoomListItemViewModel> AddRoomAsync(
        string url,
        string? groupTag,
        bool customStream,
        string? referer,
        string? userAgent,
        CancellationToken ct = default)
    {
        return RoomCatalog.AddRoomAsync(url, groupTag, customStream, referer, userAgent, ct);
    }

    public async Task AddRoomToWorkspaceAsync(Guid roomId, CancellationToken ct = default, bool startPlayback = true)
    {
        if (Layout is null)
        {
            throw new InvalidOperationException(MainWindowStatusText.WorkspaceNotInitialized);
        }

        var tiles = WorkspaceDockBuilder.EnumerateTiles(Layout).ToList();
        var existing = tiles.FirstOrDefault(tile => tile.LiveRoomId == roomId);
        if (existing is not null)
        {
            StatusText = MainWindowStatusText.RoomAlreadyInWorkspace(existing.DisplayTitle);
            return;
        }

        var room = await RoomCatalog.GetRoomOrLoadAsync(roomId, ct).ConfigureAwait(true);
        if (room is null)
        {
            throw new InvalidOperationException(MainWindowStatusText.RoomNotFound);
        }

        // 自动适配模式：按“已有房间 + 新房间”的数量重算最优网格。
        if (!IsCustomLayout)
        {
            var rooms = tiles
                .Where(tile => tile.HasRoom)
                .Select(tile => RoomCatalog.RoomsById.GetValueOrDefault(tile.LiveRoomId))
                .Where(roomItem => roomItem is not null)
                .Select(roomItem => roomItem!)
                .ToList();
            rooms.Add(room);
            await FitRoomsAsync(rooms, MainWindowStatusText.RoomAdded(room.Alias), ct, startPlayback).ConfigureAwait(true);
            SyncDanmakuSubscriptions();
            return;
        }

        // 自定义比例模式：不重排全局，只填入空窗格；没有空窗格时拆分最后一个窗格。
        var empty = tiles.FirstOrDefault(tile => tile.IsPlaceholder);
        if (empty is not null)
        {
            empty.Assign(room);
            LayoutProfiles.MarkDirty();
            StatusText = MainWindowStatusText.RoomAddedToWorkspace(empty.DisplayTitle);
            if (startPlayback)
            {
                if (IsMasterMuted)
                {
                    _players.EnsurePlayer(empty).SetMute(true);
                }

                await _players.StartAsync(empty, ct).ConfigureAwait(true);
            }

            SyncDanmakuSubscriptions();
            return;
        }

        await AppendPaneAsync(room, tiles, ct, startPlayback).ConfigureAwait(true);
        SyncDanmakuSubscriptions();
    }

    /// <summary>一键自适应：按当前活跃房间数重排，并清除“自定义比例”标记。</summary>
    public async Task AutoFitAsync(CancellationToken ct = default, bool startPlayback = true)
    {
        if (Layout is null)
        {
            return;
        }

        // 自由画布与 Dock 是两个宿主：必须先由视图把宿主切回 Dock 再重建布局，
        // 否则仍挂在画布视觉树上的播放器被销毁会闪退。
        var exitedFreeform = await ExitFreeformForTiledLayoutAsync().ConfigureAwait(true);

        CaptureCustomLayoutSnapshot();

        var rooms = WorkspaceDockBuilder.EnumerateTiles(Layout)
            .Where(tile => tile.HasRoom)
            .Select(tile => RoomCatalog.RoomsById.GetValueOrDefault(tile.LiveRoomId))
            .Where(room => room is not null)
            .Select(room => room!)
            .ToList();

        // 行列数不变时只把现有分割线归位，不销毁播放器：
        // 这样音频的静音/音量、当前画面和房间在线状态都不会被重置。
        var current = WorkspaceDockBuilder.GetGridDimensions(Layout);
        var (desiredRows, desiredColumns) = WorkspaceDockBuilder.CalculateAutoFitGrid(
            Math.Max(1, rooms.Count), _workspaceAspect);
        var allTiles = WorkspaceDockBuilder.EnumerateTiles(Layout).ToList();
        var currentRoomCount = allTiles.Count(tile => tile.HasRoom);
        // 有空格时必须重建：否则会把空窗格留在网格里，3 路无法收成“上 1 下 2”。
        // 主副屏布局的行列口径与网格不同，统一走重建，避免把主副屏当成“行列未变”的网格。
        // 从自由画布退回平铺时，宿主切换会解绑每一格的播放器（tile.PlayerView = null）；
        // 此时即使行列数与目标一致也不能只归位比例，否则窗格里没有播放器、直播间不会自动加载。
        if (!exitedFreeform &&
            !IsHeroLayout &&
            rooms.Count == currentRoomCount &&
            allTiles.Count == rooms.Count &&
            current.Rows == desiredRows &&
            current.Columns == desiredColumns &&
            WorkspaceDockBuilder.ResetProportions(Layout))
        {
            SetCustomLayout(false);
            LayoutProfiles.MarkDirty();
            StatusText = rooms.Count == 0 ? MainWindowStatusText.AutoFitReset() : MainWindowStatusText.AutoFitApplied(rooms.Count);
            ProportionsRestored?.Invoke(this, EventArgs.Empty);
            return;
        }

        await FitRoomsAsync(rooms, rooms.Count == 0 ? MainWindowStatusText.AutoFitReset() : MainWindowStatusText.AutoFitAppliedShort(rooms.Count), ct, startPlayback)
            .ConfigureAwait(true);
    }

    /// <summary>把当前自定义比例（结构 + 每格房间）暂存，供一键自适应后恢复。</summary>
    private void CaptureCustomLayoutSnapshot()
    {
        if (!IsCustomLayout || Layout is null)
        {
            return;
        }

        _customLayoutSnapshotJson = SerializeLayout(Layout);
        _customLayoutSnapshotSlots = WorkspaceLayoutCoordinator.CreateLayoutSlots(
            WorkspaceDockBuilder.EnumerateTiles(Layout),
            Guid.Empty);
        _customLayoutSnapshotDirty = LayoutProfiles.IsDirty;
        CanRestoreCustomLayout = true;
    }

    /// <summary>恢复被「一键自适应」覆盖前的自定义比例；不写入方案库。</summary>
    public async Task RestoreCustomLayoutAsync(CancellationToken ct = default)
    {
        if (_customLayoutSnapshotJson is null || _customLayoutSnapshotSlots is null)
        {
            return;
        }

        // 自由布局下恢复比例：先把宿主切回 Dock，否则比例会套到隐藏的 Dock 树上。
        var exitedFreeform = await ExitFreeformForTiledLayoutAsync().ConfigureAwait(true);

        // 同一批 PaneId 的方案切换会走 LoadProfileAsync 的原地复用分支，
        // 该分支不替换 Dock 树，因此不会应用快照里的 Proportion。
        // 恢复比例时直接把快照比例套回现有树，播放器完全不动。
        if (Layout is not null)
        {
            IRootDock? snapshot = null;
            try
            {
                snapshot = _serializer.Deserialize<IRootDock>(_customLayoutSnapshotJson);
            }
            catch (Exception ex)
            {
                StatusText = MainWindowStatusText.RatioSnapshotParseFailed(ex.Message);
            }

            if (snapshot is not null && WorkspaceDockBuilder.TryApplyProportions(Layout, snapshot))
            {
                SetCustomLayout(true);
                SetHeroLayout(WorkspaceDockBuilder.ContainsDockId(snapshot, "workspace-hero"));
                LayoutProfiles.RestoreDirty(_customLayoutSnapshotDirty);
                ClearCustomLayoutSnapshot();
                StatusText = MainWindowStatusText.RatioRestored();
                ProportionsRestored?.Invoke(this, EventArgs.Empty);
                // 从自由画布切回时宿主切换已解绑播放器，恢复比例不会重建布局，必须补一次起播。
                if (exitedFreeform)
                {
                    await StartWorkspacePlayersAsync(ct).ConfigureAwait(true);
                }

                return;
            }
        }

        // 结构不一致（或快照损坏）时才走完整重建，避免把比例套到错误的窗格上。
        var profile = new LayoutProfile
        {
            Name = MainWindowStatusText.CustomRatioRestoreProfileName,
            DockLayoutJson = _customLayoutSnapshotJson,
            IsCustomLayout = true
        };
        foreach (var slot in _customLayoutSnapshotSlots)
        {
            profile.Slots.Add(new LayoutSlot
            {
                LayoutProfileId = profile.Id,
                LiveRoomId = slot.LiveRoomId,
                PaneId = slot.PaneId,
                DefaultMuted = slot.DefaultMuted,
                IsFocusSlot = slot.IsFocusSlot,
                PreferredQualityId = slot.PreferredQualityId
            });
        }

        await LoadProfileAsync(profile).ConfigureAwait(true);
        SetCustomLayout(true);
        LayoutProfiles.RestoreDirty(_customLayoutSnapshotDirty);
        ClearCustomLayoutSnapshot();
        StatusText = MainWindowStatusText.RatioRestoredWithRebuild();
        ProportionsRestored?.Invoke(this, EventArgs.Empty);
    }

    private void ClearCustomLayoutSnapshot()
    {
        _customLayoutSnapshotJson = null;
        _customLayoutSnapshotSlots = null;
        _customLayoutSnapshotDirty = false;
        CanRestoreCustomLayout = false;
    }

    public Task SaveAsync(CancellationToken ct = default) => LayoutProfiles.SaveAsync(ct);

    public Task SaveAsAsync(string name, CancellationToken ct = default) => LayoutProfiles.SaveAsAsync(name, ct);

    public void MarkDirty() => LayoutProfiles.MarkDirty();

    public void SetStatus(string message) => StatusText = message;

    /// <summary>订阅窗格的双击全屏/移出工作区请求；每个窗格只订阅一次。</summary>
    private void WireTileInteractions(IRootDock? layout)
    {
        foreach (var tile in WorkspaceDockBuilder.EnumerateTiles(layout))
        {
            if (!_wiredTiles.Add(tile))
            {
                continue;
            }

            tile.FocusRequested += OnTileFocusRequested;
            tile.RemoveRequested += OnTileRemoveRequested;
            tile.SwapRequested += OnTileSwapRequested;
        }
    }

    /// <summary>退订并移出指定布局下所有窗格的交互事件，防止已重建/移除的窗格继续滞留在 _wiredTiles 中。</summary>
    private void UnwireTileInteractions(IRootDock? layout)
    {
        if (layout is null)
        {
            return;
        }

        foreach (var tile in WorkspaceDockBuilder.EnumerateTiles(layout))
        {
            UnwireTileInteraction(tile);
        }
    }

    private void UnwireTileInteraction(RoomTileViewModel tile)
    {
        if (!_wiredTiles.Remove(tile))
        {
            return;
        }

        tile.FocusRequested -= OnTileFocusRequested;
        tile.RemoveRequested -= OnTileRemoveRequested;
        tile.SwapRequested -= OnTileSwapRequested;
    }

    private void OnTileSwapRequested(object? sender, RoomTileViewModel target)
    {
        if (sender is RoomTileViewModel source)
        {
            _ = RunSafeAsync(() => SwapPanesAsync(source, target), "交换窗格");
        }
    }

    /// <summary>拖拽两个窗格互换房间：保留窗格位置，交换房间内容并重建两路播放器。</summary>
    private async Task SwapPanesAsync(RoomTileViewModel source, RoomTileViewModel target)
    {
        if (ReferenceEquals(source, target) || source.IsPlaceholder || target.IsPlaceholder)
        {
            return;
        }

        if (!RoomCatalog.RoomsById.TryGetValue(source.LiveRoomId, out var sourceRoom) ||
            !RoomCatalog.RoomsById.TryGetValue(target.LiveRoomId, out var targetRoom))
        {
            return;
        }

        _pendingFocusResumes.Remove(source.PaneId);
        _pendingFocusResumes.Remove(target.PaneId);
        _players.RemovePlayer(source);
        _players.RemovePlayer(target);

        source.ClearRoom();
        target.ClearRoom();
        source.Assign(targetRoom);
        target.Assign(sourceRoom);

        if (IsMasterMuted)
        {
            _players.EnsurePlayer(source).SetMute(true);
            _players.EnsurePlayer(target).SetMute(true);
        }

        await Task.WhenAll(
            _players.StartAsync(source),
            _players.StartAsync(target)).ConfigureAwait(true);

        LayoutProfiles.MarkDirty();
        StatusText = MainWindowStatusText.RoomsSwapped(source.DisplayTitle, target.DisplayTitle);
        SyncDanmakuSubscriptions();
    }

    private void OnTileFocusRequested(object? sender, EventArgs e)
    {
        if (sender is RoomTileViewModel tile)
        {
            _ = RunSafeAsync(() => ToggleFocusAsync(tile), "切换焦点全屏");
        }
    }

    private void OnTileRemoveRequested(object? sender, EventArgs e)
    {
        if (sender is RoomTileViewModel tile)
        {
            _ = RunSafeAsync(() => RemoveRoomFromWorkspaceAsync(tile), "移除窗格");
        }
    }

    /// <summary>双击同一窗格在「全屏」和普通平铺之间切换。</summary>
    public void ToggleFocus(RoomTileViewModel tile) => _ = RunSafeAsync(() => ToggleFocusAsync(tile), "切换焦点全屏");

    private void CancelPendingFocusResume(bool clearPendingStates = false)
    {
        var previous = _focusResumeCts;
        _focusResumeCts = null;
        if (clearPendingStates)
        {
            _pendingFocusResumes.Clear();
        }

        if (previous is not null)
        {
            previous.Cancel();
            previous.Dispose();
        }
    }

    /// <summary>
    /// 进入焦点前处理后台窗格：全部静音（只保留浮层声音）、暂停（焦点期间只允许一个
    /// 播放器解码/合成，否则隐藏窗格的 mpv 仍在 60fps 抢 GPU，弹幕会掉到 40 多帧）、
    /// 清空弹幕叠层（让共享帧循环把隐藏窗格移出）。进入前的静音/暂停状态与时间点会记录，退出时按停留时长分级恢复。
    /// </summary>
    internal void PrepareFocusBackgroundPanes()
    {
        CancelPendingFocusResume(clearPendingStates: false);
        var now = FocusClock();
        if (_pendingFocusResumes.Count > 0)
        {
            var earliest = _pendingFocusResumes.Values.Min(static entry => entry.EnteredAt);
            _focusEnteredAt = earliest < now ? earliest : now;
        }
        else
        {
            _focusEnteredAt = now;
        }

        _focusMuteSnapshot = new Dictionary<string, bool>(StringComparer.Ordinal);
        _focusPauseSnapshot = new Dictionary<string, FocusBackgroundSnapshot>(StringComparer.Ordinal);
        if (Layout is null)
        {
            return;
        }

        foreach (var candidate in WorkspaceDockBuilder.EnumerateTiles(Layout))
        {
            if (candidate.PlayerView is not { } existing)
            {
                continue;
            }

            bool wasMutedBeforeFocus;
            if (IsMasterMuted && candidate.HasRoom && _masterMuteSnapshot is not null
                && _masterMuteSnapshot.TryGetValue(candidate.LiveRoomId, out var preMasterMuted))
            {
                wasMutedBeforeFocus = preMasterMuted;
            }
            else if (IsMasterMuted)
            {
                wasMutedBeforeFocus = true;
            }
            else
            {
                wasMutedBeforeFocus = existing.IsMuted;
            }

            _focusMuteSnapshot[candidate.PaneId] = wasMutedBeforeFocus;
            existing.SetMute(true);

            FocusBackgroundSnapshot pauseSnapshot;
            if (_pendingFocusResumes.TryGetValue(candidate.PaneId, out var pendingResume))
            {
                // 上一轮退出焦点的后台追实时尚未跑完就被再次进入焦点打断：
                // 沿用首轮进入焦点前的原始快照，防止被中途取消态误记为用户手动暂停或未开播。
                pauseSnapshot = pendingResume.Snapshot;
            }
            else
            {
                pauseSnapshot = new FocusBackgroundSnapshot(existing.IsPaused, existing.State == PlayerState.Playing);
            }

            _focusPauseSnapshot[candidate.PaneId] = pauseSnapshot;
            if (!existing.IsPaused)
            {
                existing.SetPaused(true);
            }

            existing.ClearDanmaku();
        }
    }

    /// <summary>
    /// 退出焦点时恢复后台窗格：用户原本手动暂停的保持暂停；短时焦点直接取消暂停；
    /// 中等时长并发复拉当前清晰度追实时；长时焦点并发完整刷新重新解析地址。
    /// </summary>
    private Task? RestoreFocusPauseState()
    {
        var snapshots = _focusPauseSnapshot;
        var enteredAt = _focusEnteredAt;
        _focusPauseSnapshot = null;
        _focusEnteredAt = null;
        if (snapshots is null)
        {
            return null;
        }

        var now = FocusClock();
        var effectiveEnteredAt = enteredAt ?? now;
        var focusDuration = now - effectiveEnteredAt;
        if (focusDuration < TimeSpan.Zero)
        {
            focusDuration = TimeSpan.Zero;
        }

        var reloadTiles = new List<RoomTileViewModel>();
        var refreshTiles = new List<RoomTileViewModel>();

        if (Layout is not null)
        {
            foreach (var candidate in WorkspaceDockBuilder.EnumerateTiles(Layout))
            {
                if (candidate.PlayerView is not { } player
                    || !snapshots.TryGetValue(candidate.PaneId, out var snapshot)
                    || snapshot.WasPaused)
                {
                    _pendingFocusResumes.Remove(candidate.PaneId);
                    continue;
                }

                // 进入焦点前未处于播放态的窗格不额外刷流，仅解除暂停即可。
                if (!snapshot.WasPlaying || !candidate.HasRoom)
                {
                    _pendingFocusResumes.Remove(candidate.PaneId);
                    player.SetPaused(false);
                    continue;
                }

                var action = FocusResumePolicy.Decide(
                    wasPausedBeforeFocus: false,
                    focusDuration,
                    hasCurrentQuality: player.CurrentQuality is not null);
                switch (action)
                {
                    case FocusResumeAction.ResumeOnly:
                        _pendingFocusResumes.Remove(candidate.PaneId);
                        player.SetPaused(false);
                        break;
                    case FocusResumeAction.ReloadCurrentQuality:
                        _pendingFocusResumes[candidate.PaneId] = new PendingFocusResumeState(snapshot, effectiveEnteredAt);
                        reloadTiles.Add(candidate);
                        break;
                    case FocusResumeAction.FullRefresh:
                        _pendingFocusResumes[candidate.PaneId] = new PendingFocusResumeState(snapshot, effectiveEnteredAt);
                        refreshTiles.Add(candidate);
                        break;
                }
            }
        }

        if (reloadTiles.Count == 0 && refreshTiles.Count == 0)
        {
            return null;
        }

        CancelPendingFocusResume(clearPendingStates: false);
        var resumeCts = new CancellationTokenSource();
        _focusResumeCts = resumeCts;
        var token = resumeCts.Token;

        return RunSafeAsync(async () =>
        {
            async Task ResumeSingleAsync(RoomTileViewModel tile, bool fullRefresh)
            {
                if (fullRefresh)
                {
                    await _players.RefreshTileAsync(tile, token).ConfigureAwait(true);
                }
                else
                {
                    await _players.ReloadLiveEdgeAsync(tile, token).ConfigureAwait(true);
                }

                if (!token.IsCancellationRequested && !_disposed)
                {
                    _pendingFocusResumes.Remove(tile.PaneId);
                }
            }

            try
            {
                var tasks = new List<Task>(reloadTiles.Count + refreshTiles.Count);
                foreach (var tile in reloadTiles)
                {
                    tasks.Add(ResumeSingleAsync(tile, fullRefresh: false));
                }

                foreach (var tile in refreshTiles)
                {
                    tasks.Add(ResumeSingleAsync(tile, fullRefresh: true));
                }

                await Task.WhenAll(tasks).ConfigureAwait(true);
            }
            finally
            {
                if (ReferenceEquals(_focusResumeCts, resumeCts))
                {
                    _focusResumeCts = null;
                }

                resumeCts.Dispose();
            }
        }, "恢复工作区实时画面");
    }

    /// <summary>测试接缝：替换焦点停留时长时钟（默认 UTC 当前时间）。</summary>
    internal Func<DateTimeOffset> FocusClock { get; set; } = static () => DateTimeOffset.UtcNow;

    /// <summary>最近一次退出焦点触发的后台并发追实时任务（测试可精准等待，生产不阻塞 UI）。</summary>
    internal Task? LastFocusResumeTask { get; private set; }

    /// <summary>测试接缝：替换工作区窗格播放器工厂（null 时创建真实 MpvPlayerView）。</summary>
    internal Func<IWorkspacePlayer>? WorkspacePlayerFactory { get; set; }

    /// <summary>测试接缝：替换焦点全屏浮层播放器工厂（null 时创建真实 MpvPlayerView）。</summary>
    internal Func<RoomTileViewModel, IWorkspacePlayer>? FocusPlayerFactory { get; set; }

    /// <summary>测试接缝：替换焦点浮层启动挂载延时（默认 Task.Delay）。</summary>
    internal Func<TimeSpan, CancellationToken, Task> FocusStartupDelay { get; set; } =
        static (delay, ct) => Task.Delay(delay, ct);

    /// <summary>测试接缝：访问工作区播放器管理器以验证后台起播与焦点全屏的联动。</summary>
    internal WorkspacePlayerManager WorkspacePlayers => _players;

    /// <summary>
    /// 焦点全屏期间，若后台窗格因断流重连或离线复检重新起播进入 Playing，
    /// 自动补做静音与暂停并记录快照，防止隐藏窗格恢复解码抢占 GPU 或漏声。
    /// </summary>
    private void OnWorkspacePlayerBecamePlaying(RoomTileViewModel tile, IWorkspacePlayer player)
    {
        if (_disposed)
        {
            return;
        }

        if (IsMasterMuted)
        {
            player.SetMute(true);
        }

        if (!IsFocused || ReferenceEquals(player, _activeFocusPlayer))
        {
            return;
        }

        _focusMuteSnapshot ??= new Dictionary<string, bool>(StringComparer.Ordinal);
        _focusMuteSnapshot.TryAdd(tile.PaneId, player.IsMuted);

        _focusPauseSnapshot ??= new Dictionary<string, FocusBackgroundSnapshot>(StringComparer.Ordinal);
        if (_focusPauseSnapshot.TryGetValue(tile.PaneId, out var existingSnapshot))
        {
            _focusPauseSnapshot[tile.PaneId] = existingSnapshot with { WasPlaying = true };
        }
        else
        {
            _focusPauseSnapshot[tile.PaneId] = new FocusBackgroundSnapshot(WasPaused: false, WasPlaying: true);
        }

        player.SetMute(true);
        player.SetPaused(true);
        player.ClearDanmaku();
    }

    private static StreamQuality? SelectFocusQuality(RoomStatus status)
        => QualityPolicy.Choose(status, 1080, 1, true)
           ?? status.AvailableQualities.FirstOrDefault();

    /// <summary>
    /// 全屏用独立 MpvPlayerView 浮层播放，避免移动原窗格的 OpenGL 控件。
    /// 原窗格播放器全部静音，只保留浮层声音。
    /// </summary>
    public async Task ToggleFocusAsync(RoomTileViewModel tile)
    {
        if (Layout is null || tile.IsPlaceholder || tile.Status is null)
        {
            return;
        }

        if (ReferenceEquals(_focusedTile, tile))
        {
            ExitFocus();
            return;
        }

        ExitFocus();

        var quality = SelectFocusQuality(tile.Status);
        if (quality is null)
        {
            StatusText = MainWindowStatusText.FullscreenNoQuality();
            return;
        }

        PrepareFocusBackgroundPanes();

        ApplyFocusTileState(tile);
        ShowFocusHint();

        // DataContext 指向原窗格 tile：弹幕开关、标题等绑定在浮层里同样生效。
        IWorkspacePlayer player;
        if (FocusPlayerFactory is not null)
        {
            player = FocusPlayerFactory(tile);
            FocusPlayer = player as MpvPlayerView;
        }
        else
        {
            var mpvPlayer = new MpvPlayerView { RoomTitle = tile.DisplayTitle, DataContext = tile };
            player = mpvPlayer;
            FocusPlayer = mpvPlayer;
        }

        player.DanmakuMasterEnabled = _danmakuMasterEnabled;
        player.DanmakuStickersEnabled = _danmakuStickersEnabled;
        player.DanmakuEmoteImagesEnabled = _danmakuEmoteImagesEnabled;
        if (IsMasterMuted)
        {
            player.SetMute(true);
        }

        var focusCts = new CancellationTokenSource();
        var token = focusCts.Token;
        EventHandler reloadHandler = (_, _) => _ = RunSafeAsync(() => ReloadFocusPlayerAsync(tile, player, token), "重连焦点播放器");
        player.RefreshRequested += reloadHandler;
        player.ReconnectRequested += reloadHandler;

        _focusCts = focusCts;
        _focusReloadHandler = reloadHandler;
        _activeFocusPlayer = player;
        StatusText = MainWindowStatusText.FullscreenEntered(tile.DisplayTitle);

        try
        {
            // 让浮层先完成挂载/GL 初始化，再 loadfile。
            await FocusStartupDelay(TimeSpan.FromMilliseconds(150), token);
            if (token.IsCancellationRequested || !ReferenceEquals(_activeFocusPlayer, player))
            {
                return;
            }

            await player.PlayAsync(quality, token);
        }
        catch (OperationCanceledException)
        {
            // 退出焦点或切换焦点房间时的正常取消，静默返回。
        }
        catch (ObjectDisposedException)
        {
            // 焦点浮层在起播完成前已被 ExitFocus 释放，静默返回。
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && ReferenceEquals(_activeFocusPlayer, player))
            {
                StatusText = MainWindowStatusText.FullscreenPlayFailed(ex.Message);
            }
        }
    }

    private async Task ReloadFocusPlayerAsync(
        RoomTileViewModel tile,
        IWorkspacePlayer player,
        CancellationToken focusToken)
    {
        if (_disposed || focusToken.IsCancellationRequested || !ReferenceEquals(_activeFocusPlayer, player))
        {
            return;
        }

        var previousReload = _focusReloadCts;
        var reloadCts = CancellationTokenSource.CreateLinkedTokenSource(focusToken);
        _focusReloadCts = reloadCts;
        previousReload?.Cancel();

        var token = reloadCts.Token;
        try
        {
            var status = tile.Status;
            if (tile.HasRoom)
            {
                try
                {
                    var provider = _services.Platforms.GetProvider(tile.Platform);
                    var cookie = await _services.Credentials.GetCookieAsync(tile.Platform, token);
                    var fresh = await provider.GetRoomStatusAsync(tile.RoomId, cookie, token);
                    if (fresh.IsLive && fresh.AvailableQualities.Count > 0)
                    {
                        tile.Status = fresh;
                        status = fresh;
                    }
                    else if (!fresh.IsLive)
                    {
                        if (!token.IsCancellationRequested && ReferenceEquals(_activeFocusPlayer, player))
                        {
                            player.ShowOffline("主播未开播");
                        }

                        return;
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception)
                {
                    // 平台刷新失败时回退使用当前已知房间状态按焦点策略重连。
                }
            }

            if (token.IsCancellationRequested || !ReferenceEquals(_activeFocusPlayer, player))
            {
                return;
            }

            var quality = status is null ? null : SelectFocusQuality(status);
            if (quality is null)
            {
                StatusText = MainWindowStatusText.FullscreenNoQuality();
                return;
            }

            await player.PlayAsync(quality, token);
        }
        catch (OperationCanceledException)
        {
            // 退出焦点或被新一轮刷新/重连取代。
        }
        catch (ObjectDisposedException)
        {
            // 焦点浮层已释放。
        }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested && ReferenceEquals(_activeFocusPlayer, player))
            {
                player.ShowFailed(ex.Message);
                StatusText = MainWindowStatusText.FullscreenPlayFailed(ex.Message);
            }
        }
        finally
        {
            if (ReferenceEquals(_focusReloadCts, reloadCts))
            {
                _focusReloadCts = null;
            }

            reloadCts.Dispose();
        }
    }

    public void ExitFocus()
    {
        if (_focusedTile is null)
        {
            return;
        }

        var focusReloadCts = _focusReloadCts;
        _focusReloadCts = null;
        focusReloadCts?.Cancel();

        var focusCts = _focusCts;
        _focusCts = null;
        if (focusCts is not null)
        {
            focusCts.Cancel();
            focusCts.Dispose();
        }

        var player = _activeFocusPlayer ?? FocusPlayer;
        var reloadHandler = _focusReloadHandler;
        _focusReloadHandler = null;
        _activeFocusPlayer = null;
        FocusPlayer = null;
        if (player is not null)
        {
            if (reloadHandler is not null)
            {
                player.RefreshRequested -= reloadHandler;
                player.ReconnectRequested -= reloadHandler;
            }

            player.Dispose();
        }

        // 先清 _focusedTile（使 IsFocused 变为 false），避免后续并发追实时立即进入 Playing 时
        // 被 OnWorkspacePlayerBecamePlaying 误判仍在焦点中而重新暂停静音。
        _focusedTile = null;

        if (_focusMuteSnapshot is not null && Layout is not null)
        {
            foreach (var candidate in WorkspaceDockBuilder.EnumerateTiles(Layout))
            {
                if (IsMasterMuted)
                {
                    candidate.PlayerView?.SetMute(true);
                }
                else if (_focusMuteSnapshot.TryGetValue(candidate.PaneId, out var muted))
                {
                    candidate.PlayerView?.SetMute(muted);
                }
            }
        }

        _focusMuteSnapshot = null;
        LastFocusResumeTask = RestoreFocusPauseState();
        HideFocusHint();
        OnPropertyChanged(nameof(IsFocused));
        OnPropertyChanged(nameof(FocusedTitle));
        OnPropertyChanged(nameof(ShowDockWorkspace));
        OnPropertyChanged(nameof(ShowFreeformCanvas));
        OnPropertyChanged(nameof(ShouldPushDanmakuToTiles));
        StatusText = MainWindowStatusText.FullscreenExited();
    }

    /// <summary>把焦点态落到窗格上并广播渲染相关的可见性变化（供全屏入口与回归测试复用）。</summary>
    internal void ApplyFocusTileState(RoomTileViewModel tile)
    {
        _focusedTile = tile;
        OnPropertyChanged(nameof(IsFocused));
        OnPropertyChanged(nameof(FocusedTitle));
        OnPropertyChanged(nameof(ShowDockWorkspace));
        OnPropertyChanged(nameof(ShowFreeformCanvas));
        OnPropertyChanged(nameof(ShouldPushDanmakuToTiles));
    }

    private void ShowFocusHint()
    {
        IsFocusHintVisible = true;
        _focusHintTimer?.Stop();
        _focusHintTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _focusHintTimer.Tick += (_, _) =>
        {
            _focusHintTimer?.Stop();
            IsFocusHintVisible = false;
        };
        _focusHintTimer.Start();
    }

    private void HideFocusHint()
    {
        _focusHintTimer?.Stop();
        _focusHintTimer = null;
        IsFocusHintVisible = false;
    }

    /// <summary>顶部全部静音：首次按 LiveRoomId 记录每路静音状态，恢复时按房间还原，避免互换/重排后错位。</summary>
    public void ToggleMasterMute()
    {
        var activeFocusPlayer = _activeFocusPlayer ?? FocusPlayer;
        if (Layout is null && activeFocusPlayer is null)
        {
            return;
        }

        if (!IsMasterMuted)
        {
            _masterMuteSnapshot = new Dictionary<Guid, bool>();
            foreach (var tile in WorkspaceDockBuilder.EnumerateTiles(Layout))
            {
                var player = tile.PlayerView;
                if (player is null)
                {
                    continue;
                }

                if (tile.HasRoom)
                {
                    var originalMuted = IsFocused
                        && _focusMuteSnapshot is not null
                        && _focusMuteSnapshot.TryGetValue(tile.PaneId, out var preFocusMuted)
                        ? preFocusMuted
                        : player.IsMuted;
                    _masterMuteSnapshot[tile.LiveRoomId] = originalMuted;
                }

                player.SetMute(true);
            }

            if (activeFocusPlayer is { } focusPlayer)
            {
                _masterMuteFocusWasMuted = focusPlayer.IsMuted;
                focusPlayer.SetMute(true);
            }
            else
            {
                _masterMuteFocusWasMuted = null;
            }

            IsMasterMuted = true;
            StatusText = MainWindowStatusText.AllMuted();
            return;
        }

        if (_masterMuteSnapshot is not null)
        {
            foreach (var tile in WorkspaceDockBuilder.EnumerateTiles(Layout))
            {
                if (IsFocused)
                {
                    // 焦点尚未退出时保持后台隐藏窗格静音，把恢复后的真实静音态回写到 _focusMuteSnapshot 留待退出焦点时应用。
                    _focusMuteSnapshot ??= new Dictionary<string, bool>(StringComparer.Ordinal);
                    var restoredMuted = tile.HasRoom && _masterMuteSnapshot.TryGetValue(tile.LiveRoomId, out var savedMuted)
                        ? savedMuted
                        : true;
                    _focusMuteSnapshot[tile.PaneId] = restoredMuted;
                    tile.PlayerView?.SetMute(true);
                }
                else if (tile.HasRoom && _masterMuteSnapshot.TryGetValue(tile.LiveRoomId, out var muted))
                {
                    tile.PlayerView?.SetMute(muted);
                }
            }
        }

        if (activeFocusPlayer is { } restoredFocusPlayer)
        {
            restoredFocusPlayer.SetMute(_masterMuteFocusWasMuted ?? false);
        }

        _masterMuteSnapshot = null;
        _masterMuteFocusWasMuted = null;
        IsMasterMuted = false;
        StatusText = MainWindowStatusText.MuteRestored();
    }

    /// <summary>把房间移出工作区：停止播放并清空窗格，主库记录保留。</summary>
    public Task UpdateRoomAsync(
        Guid roomId,
        string alias,
        string? groupTag,
        int displayNumber,
        CancellationToken ct = default)
    {
        return UpdateRoomCoreAsync(roomId, alias, groupTag, displayNumber, rawUrl: null, referer: null, userAgent: null, ct);
    }

    /// <summary>
    /// 更新房间信息；<paramref name="rawUrl"/> 仅对自定义清流生效（替换带新 Token 的地址），
    /// 同时可更新 Referer / User-Agent 请求头并重新拉起播放以应用新地址。
    /// </summary>
    public Task UpdateRoomAsync(
        Guid roomId,
        string alias,
        string? groupTag,
        int displayNumber,
        string? rawUrl,
        string? referer,
        string? userAgent,
        CancellationToken ct = default)
    {
        return UpdateRoomCoreAsync(roomId, alias, groupTag, displayNumber, rawUrl, referer, userAgent, ct);
    }

    private async Task UpdateRoomCoreAsync(
        Guid roomId,
        string alias,
        string? groupTag,
        int displayNumber,
        string? rawUrl,
        string? referer,
        string? userAgent,
        CancellationToken ct)
    {
        var (room, streamUrlChanged) = await RoomCatalog.UpdateRoomRecordAsync(
            roomId, alias, groupTag, displayNumber, rawUrl, referer, userAgent, ct).ConfigureAwait(true);

        if (Layout is not null)
        {
            foreach (var tile in WorkspaceDockBuilder.EnumerateTiles(Layout).Where(tile => tile.LiveRoomId == roomId))
            {
                tile.UpdateMetadata(room);
                if (tile.PlayerView is { } player)
                {
                    player.RoomTitle = tile.DisplayTitle;
                }

                // 清流换成新地址后需要重新解析并拉起播放，否则会继续拉旧 URL。
                if (streamUrlChanged && tile.HasRoom && tile.PlayerView is not null)
                {
                    _players.InvalidateRoomStatusCache(roomId);
                    await _players.StartAsync(tile, ct).ConfigureAwait(true);
                }
            }
        }

        await RoomCatalog.ReloadRoomsAsync(ct).ConfigureAwait(true);

        StatusText = MainWindowStatusText.RoomUpdated(room.Alias);
    }

    public Task DeleteRoomAsync(Guid roomId, CancellationToken ct = default)
    {
        return RoomCatalog.DeleteRoomAsync(roomId, ct);
    }

    public async Task RemoveRoomFromWorkspaceAsync(RoomTileViewModel tile)
    {
        if (_focusedTile == tile)
        {
            ExitFocus();
        }

        var title = tile.DisplayTitle;

        if (IsFreeformMode || Layout is null)
        {
            _pendingFocusResumes.Remove(tile.PaneId);
            _players.RemovePlayer(tile);
            UnwireTileInteraction(tile);
            tile.ClearRoom();

            // 自由布局：窗格挂在 FreeformCanvas 上，改 Dock 模型并让画布同步即可，不重建 Dock 宿主。
            var removedFromModel = WorkspaceDockBuilder.RemovePane(Layout, tile.PaneId);
            if (removedFromModel)
            {
                NotifyWorkspaceTilesChanged();
                LayoutStructureChanged?.Invoke(this, EventArgs.Empty);
            }

            if (!IsFreeformMode)
            {
                await ReflowAutoAsync(CancellationToken.None).ConfigureAwait(true);
            }

            SyncDanmakuSubscriptions();
            LayoutProfiles.MarkDirty();
            StatusText = MainWindowStatusText.RoomRemoved(title);
            NotifyWorkspaceSummaryChanged();
            return;
        }

        // Dock 宿主（自动适配 / 主副屏 / 自定义比例）：
        // 不能只 RemovePane 后原地换 Dock.Layout —— 旧 ContentPresenter 还没释放子控件，
        // 新 ContentPresenter 就再次绑定同一个 MpvPlayerView，下一次布局测量会抛
        // "already has a visual parent" 并导致白屏后闪退。这里复用自适应/主副屏的安全重建路径：
        // 先保存状态与剩余房间，销毁旧播放器并解绑跟踪，再用全新窗格模型重建整棵树。
        var keepHero = IsHeroLayout;
        var keepCustom = IsCustomLayout;
        var (playbackStates, audioStates) = CaptureRoomStates(Layout);
        var remainingTiles = WorkspaceDockBuilder.EnumerateTiles(Layout)
            .Where(candidate => candidate.HasRoom && !ReferenceEquals(candidate, tile))
            .ToList();
        var rooms = remainingTiles
            .Select(candidate => RoomCatalog.RoomsById.GetValueOrDefault(candidate.LiveRoomId))
            .Where(room => room is not null)
            .Select(room => room!)
            .ToList();

        ExitFocus();
        DisposePlayers(Layout);
        UnwireTileInteraction(tile);
        DetachLayoutTracking();
        tile.ClearRoom();

        IRootDock rebuilt;
        if (rooms.Count == 0)
        {
            rebuilt = _dockBuilder.CreateAutoFit(0, _workspaceAspect, paneId => CreateRebuiltTile(paneId, null, playbackStates));
            keepHero = false;
            keepCustom = false;
        }
        else if (keepHero)
        {
            var index = 0;
            rebuilt = _dockBuilder.CreateHeroAndSideColumn(rooms.Count, paneId =>
            {
                var room = index < rooms.Count ? rooms[index++] : null;
                return CreateRebuiltTile(paneId, room, playbackStates);
            });
            keepHero = rooms.Count > 2;
        }
        else if (keepCustom)
        {
            // 自定义比例：克隆现有结构后删掉目标窗格，保留其余比例与拆分行列。
            var tileByPaneId = remainingTiles.ToDictionary(candidate => candidate.PaneId, StringComparer.Ordinal);
            rebuilt = _dockBuilder.CloneStructure(Layout, paneId =>
            {
                var old = tileByPaneId.GetValueOrDefault(paneId);
                var room = old is null ? null : RoomCatalog.RoomsById.GetValueOrDefault(old.LiveRoomId);
                return CreateRebuiltTile(paneId, room, playbackStates);
            });

            if (!WorkspaceDockBuilder.RemovePane(rebuilt, tile.PaneId))
            {
                // 结构异常时退回自动适配，保证仍然能安全移除。
                var index = 0;
                rebuilt = _dockBuilder.CreateAutoFit(rooms.Count, _workspaceAspect, paneId =>
                {
                    var room = index < rooms.Count ? rooms[index++] : null;
                    return CreateRebuiltTile(paneId, room, playbackStates);
                });
                keepCustom = false;
            }
        }
        else
        {
            var index = 0;
            rebuilt = _dockBuilder.CreateAutoFit(rooms.Count, _workspaceAspect, paneId =>
            {
                var room = index < rooms.Count ? rooms[index++] : null;
                return CreateRebuiltTile(paneId, room, playbackStates);
            });
        }

        var status = keepCustom && rooms.Count > 0
            ? MainWindowStatusText.RoomRemovedKeepingRatio(title)
            : MainWindowStatusText.RoomRemoved(title);

        await ApplyRebuiltLayoutAsync(
            rebuilt,
            audioStates,
            status,
            startPlayback: true,
            isHero: keepHero,
            ct: CancellationToken.None,
            customLayout: keepCustom).ConfigureAwait(true);
    }

    /// <summary>自动模式下，房间被删除/移出后立即按剩余房间重排；自定义比例保持原结构。</summary>
    private async Task ReflowAutoAsync(CancellationToken ct)
    {
        if (IsCustomLayout || Layout is null)
        {
            return;
        }

        var rooms = WorkspaceDockBuilder.EnumerateTiles(Layout)
            .Where(tile => tile.HasRoom)
            .Select(tile => RoomCatalog.RoomsById.GetValueOrDefault(tile.LiveRoomId))
            .Where(room => room is not null)
            .Select(room => room!)
            .ToList();

        await FitRoomsAsync(rooms, rooms.Count == 0 ? MainWindowStatusText.AutoFitReset() : MainWindowStatusText.AutoAdaptedShort(rooms.Count), ct)
            .ConfigureAwait(true);
    }

    /// <summary>重排前保存每个房间的播放/音频状态，重排后恢复，避免统一静音和“未开播”闪烁。</summary>
    private (Dictionary<Guid, TilePlaybackSnapshot> Playback, Dictionary<Guid, TileAudioSnapshot> Audio)
        CaptureRoomStates(IRootDock? layout)
    {
        var playback = new Dictionary<Guid, TilePlaybackSnapshot>();
        var audio = new Dictionary<Guid, TileAudioSnapshot>();
        if (layout is null)
        {
            return (playback, audio);
        }

        foreach (var tile in WorkspaceDockBuilder.EnumerateTiles(layout).Where(tile => tile.HasRoom))
        {
            playback[tile.LiveRoomId] = new TilePlaybackSnapshot(tile.Status, tile.StateText, tile.DetailText);
            if (tile.PlayerView is { } player)
            {
                audio[tile.LiveRoomId] = new TileAudioSnapshot(player.IsMuted, player.Volume);
            }
        }

        return (playback, audio);
    }

    private RoomTileViewModel CreateRebuiltTile(
        string paneId,
        LiveRoom? room,
        IReadOnlyDictionary<Guid, TilePlaybackSnapshot> playback)
    {
        var tile = new RoomTileViewModel(paneId, room);
        if (room is not null && playback.TryGetValue(room.Id, out var snapshot))
        {
            // 先恢复旧状态文案/画质信息，起播请求发出前不会闪成“未开播”。
            tile.Status = snapshot.Status;
            tile.StateText = snapshot.StateText;
            tile.DetailText = snapshot.DetailText;
        }

        return tile;
    }

    private async Task StartRebuiltTilesAsync(
        IRootDock layout,
        IReadOnlyDictionary<Guid, TileAudioSnapshot> audio,
        CancellationToken ct)
    {
        var activeTiles = WorkspaceDockBuilder.EnumerateTiles(layout).Where(tile => tile.HasRoom).ToList();
        foreach (var tile in activeTiles)
        {
            var player = _players.EnsurePlayer(tile);
            if (audio.TryGetValue(tile.LiveRoomId, out var state))
            {
                player.SetVolume(state.Volume);
                player.SetMute(IsMasterMuted || state.Muted);
            }
            else if (IsMasterMuted)
            {
                player.SetMute(true);
            }

            player.ShowLoading(MainWindowStatusText.PlayerReconnecting);
        }

        var starts = new List<Task>(activeTiles.Count);
        foreach (var tile in activeTiles)
        {
            starts.Add(_players.StartAsync(tile, ct));
        }

        await Task.WhenAll(starts).ConfigureAwait(true);
        SyncDanmakuSubscriptions();
    }

    private async Task FitRoomsAsync(IReadOnlyList<LiveRoom> rooms, string status, CancellationToken ct, bool startPlayback = true)
    {
        ExitFocus();
        var (playbackStates, audioStates) = CaptureRoomStates(Layout);
        DisposePlayers(Layout);
        DetachLayoutTracking();

        var index = 0;
        var layout = _dockBuilder.CreateAutoFit(rooms.Count, _workspaceAspect, paneId =>
        {
            var room = index < rooms.Count ? rooms[index++] : null;
            return CreateRebuiltTile(paneId, room, playbackStates);
        });

        await ApplyRebuiltLayoutAsync(layout, audioStates, status, startPlayback, isHero: false, ct)
            .ConfigureAwait(true);
    }

    /// <summary>
    /// 切到「主副屏」布局：第一路作为主画面，其余房间在右侧纵向排列。
    /// 与一键自适应共用重建路径，房间顺序沿用当前工作区窗格顺序；播放器会重新起播以避免 OpenGL 控件搬运。
    /// </summary>
    public async Task ApplyHeroLayoutAsync(CancellationToken ct = default, bool startPlayback = true)
    {
        if (Layout is null)
        {
            return;
        }

        // 与一键自适应一致：自由布局下先切回 Dock 宿主，否则新布局只落在隐藏的 Dock 上，用户看不到效果。
        await ExitFreeformForTiledLayoutAsync().ConfigureAwait(true);

        ExitFocus();
        var rooms = WorkspaceDockBuilder.EnumerateTiles(Layout)
            .Where(tile => tile.HasRoom)
            .Select(tile => RoomCatalog.RoomsById.GetValueOrDefault(tile.LiveRoomId))
            .Where(room => room is not null)
            .Select(room => room!)
            .ToList();

        var (playbackStates, audioStates) = CaptureRoomStates(Layout);
        DisposePlayers(Layout);
        DetachLayoutTracking();

        var index = 0;
        var layout = _dockBuilder.CreateHeroAndSideColumn(rooms.Count, paneId =>
        {
            var room = index < rooms.Count ? rooms[index++] : null;
            return CreateRebuiltTile(paneId, room, playbackStates);
        });

        var status = rooms.Count <= 2
            ? MainWindowStatusText.HeroSideMinimumHint
            : MainWindowStatusText.HeroSideApplied(rooms.Count);
        await ApplyRebuiltLayoutAsync(layout, audioStates, status, startPlayback, isHero: rooms.Count > 2, ct)
            .ConfigureAwait(true);
    }

    private async Task ApplyRebuiltLayoutAsync(
        IRootDock layout,
        IReadOnlyDictionary<Guid, TileAudioSnapshot> audioStates,
        string status,
        bool startPlayback,
        bool isHero,
        CancellationToken ct,
        bool customLayout = false)
    {
        _suppressLayoutTracking = true;
        _dockBuilder.InitLayout(layout);
        Layout = layout;
        var dimensions = WorkspaceDockBuilder.GetGridDimensions(layout);
        GridRows = dimensions.Rows;
        GridColumns = dimensions.Columns;
        SetHeroLayout(isHero);
        SetCustomLayout(customLayout);
        LayoutProfiles.MarkDirty();
        _suppressLayoutTracking = false;
        AttachLayoutTracking(layout);
        WireTileInteractions(layout);
        NotifyWorkspaceSummaryChanged();
        StatusText = status;

        await Task.Yield();
        if (!startPlayback)
        {
            return;
        }

        await StartRebuiltTilesAsync(layout, audioStates, ct).ConfigureAwait(true);
    }

    /// <summary>
    /// 自定义比例下工作区已满：复制现有树并把新窗格追加到最后一个横排行，
    /// 不重排用户已有的 Proportion。
    /// </summary>
    private async Task AppendPaneAsync(LiveRoom room, IReadOnlyList<RoomTileViewModel> existingTiles, CancellationToken ct, bool startPlayback = true)
    {
        if (Layout is null)
        {
            return;
        }

        var nextNumber = existingTiles
            .Select(tile => tile.PaneId)
            .Where(id => id.StartsWith("pane-", StringComparison.Ordinal))
            .Select(id => int.TryParse(id.AsSpan(5), out var number) ? number : 0)
            .DefaultIfEmpty(0)
            .Max() + 1;
        var extra = new RoomTileViewModel($"pane-{nextNumber}", room);
        var (playbackStates, audioStates) = CaptureRoomStates(Layout);

        RoomTileViewModel Factory(string paneId)
        {
            if (string.Equals(paneId, extra.PaneId, StringComparison.Ordinal))
            {
                return extra;
            }

            var old = existingTiles.FirstOrDefault(tile => tile.PaneId == paneId);
            RoomCatalog.RoomsById.TryGetValue(old?.LiveRoomId ?? Guid.Empty, out var existingRoom);
            return CreateRebuiltTile(paneId, existingRoom, playbackStates);
        }

        ExitFocus();
        DisposePlayers(Layout);
        DetachLayoutTracking();
        var layout = _dockBuilder.CloneStructure(Layout, Factory, extra);
        _suppressLayoutTracking = true;
        _dockBuilder.InitLayout(layout);
        WorkspaceDockBuilder.BindTiles(layout, Factory);
        Layout = layout;
        var dimensions = WorkspaceDockBuilder.GetGridDimensions(layout);
        GridRows = dimensions.Rows;
        GridColumns = dimensions.Columns;
        LayoutProfiles.MarkDirty();
        _suppressLayoutTracking = false;
        AttachLayoutTracking(layout);
        WireTileInteractions(layout);
        NotifyWorkspaceSummaryChanged();
        StatusText = MainWindowStatusText.PaneSplitAdded(room.Alias);

        await Task.Yield();
        if (!startPlayback)
        {
            return;
        }

        await StartRebuiltTilesAsync(layout, audioStates, ct).ConfigureAwait(true);
    }

    private void SetCustomLayout(bool value)
    {
        if (_isCustomLayout == value)
        {
            return;
        }

        IsCustomLayout = value;
        OnPropertyChanged(nameof(LayoutModeText));
    }

    private void SetHeroLayout(bool value)
    {
        if (_isHeroLayout == value)
        {
            return;
        }

        IsHeroLayout = value;
    }

    private void AttachLayoutTracking(IRootDock layout)
    {
        DetachLayoutTracking();
        _layoutTrackingArmed = false;
        _trackedLayout = layout;
        foreach (var dockable in WorkspaceLayoutCoordinator.EnumerateDockables(layout))
        {
            if (dockable is INotifyPropertyChanged notifier)
            {
                notifier.PropertyChanged += OnLayoutPropertyChanged;
            }
        }
    }

    private void DetachLayoutTracking()
    {
        if (_trackedLayout is null)
        {
            return;
        }

        foreach (var dockable in WorkspaceLayoutCoordinator.EnumerateDockables(_trackedLayout))
        {
            if (dockable is INotifyPropertyChanged notifier)
            {
                notifier.PropertyChanged -= OnLayoutPropertyChanged;
            }
        }

        _trackedLayout = null;
    }

    private void OnLayoutPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_suppressLayoutTracking ||
            !_layoutTrackingArmed ||
            e.PropertyName != nameof(IDockable.Proportion) ||
            IsCustomLayout)
        {
            return;
        }

        SetCustomLayout(true);
        LayoutProfiles.MarkDirty();
        StatusText = MainWindowStatusText.CustomRatioEnabled();
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _toastCts?.Cancel();
        _healthTimer?.Stop();
        _healthTimer = null;
        _roomStatusTimer?.Stop();
        _roomStatusTimer = null;
        RoomCatalog.Dispose();
        _focusHintTimer?.Stop();
        _focusHintTimer = null;
        _services.Danmaku.HighlightTriggered -= OnDanmakuHighlightTriggered;
        _services.Danmaku.UnicycleBlockedUserCountChanged -= SetUnicycleBlockedUserCount;
        ReleaseDanmakuSubscriptions();
        CancelPendingFocusResume(clearPendingStates: true);
        ExitFocus();
        DetachLayoutTracking();
        DisposePlayers(Layout);
        foreach (var tile in _wiredTiles.ToArray())
        {
            UnwireTileInteraction(tile);
        }

        _players.Dispose();
        SystemStatus.Dispose();

        try
        {
            _recordingCenter?.Dispose();
            _recordingCenter = null;
        }
        catch
        {
            // 录制中心释放失败不阻塞窗口关闭。
        }

        try
        {
            _clipStudio?.Dispose();
            _clipStudio = null;
        }
        catch
        {
            // 剪辑台释放失败不阻塞窗口关闭。
        }

        // 基础设施单例（剪辑导出/ASR → 录制引擎 → 弹幕 → 插件宿主/HttpClient → SQLite 连接池）
        // 由组合根按与创建相反的顺序统一释放，ViewModel 只负责视图态退订与播放器控件销毁。
        // AppServices.Dispose 内部幂等且各步骤不抛异常，不会阻塞窗口关闭。
        _services.Dispose();
    }

    private async Task LoadProfileAsync(LayoutProfile? profile)
    {
        if (profile is null)
        {
            return;
        }

        ExitFocus();
        // V0.7：自由布局方案以 version=2 JSON 存在同一列，先识别再决定是否走 Dock 反序列化。
        var freeformDocument = FreeformLayoutDocument.LooksLikeFreeform(profile.DockLayoutJson)
            ? FreeformLayoutDocument.TryParse(profile.DockLayoutJson)
            : null;
        if (freeformDocument is null && IsFreeformMode)
        {
            // 从自由画布切换到平铺方案：同样要先让视图把宿主切回 Dock，再替换布局树。
            await ExitFreeformForTiledLayoutAsync().ConfigureAwait(true);
        }

        var previousLayout = Layout;
        var previousTiles = WorkspaceDockBuilder.EnumerateTiles(previousLayout)
            .Where(tile => tile.HasRoom)
            .ToList();
        var previousRoomIds = previousTiles
            .Select(tile => tile.LiveRoomId)
            .Distinct()
            .ToList();

        IRootDock? layout = null;

        if (freeformDocument is null && !string.IsNullOrWhiteSpace(profile.DockLayoutJson))
        {
            try
            {
                layout = _serializer.Deserialize<IRootDock>(profile.DockLayoutJson);
            }
            catch (Exception ex)
            {
                StatusText = MainWindowStatusText.ProfileDeserializeFailed(profile.Name, ex.Message);
            }
        }

        if (layout is null)
        {
            // 旧方案没有 DockLayoutJson 时，必须和“一键自适应”使用同一套行分布；
            // 不能退回 sqrt 方格，否则 3 路会变成 2×2 + 一个空窗格。
            var count = Math.Max(1, profile.Slots.Count);
            layout = _dockBuilder.CreateAutoFit(count, _workspaceAspect, paneId =>
            {
                var slot = profile.Slots.FirstOrDefault(candidate => candidate.PaneId == paneId);
                RoomCatalog.RoomsById.TryGetValue(slot?.LiveRoomId ?? Guid.Empty, out var room);
                return new RoomTileViewModel(paneId, room)
                {
                    IsDanmakuVisible = slot?.DefaultDanmakuVisible ?? false
                };
            });
        }
        else
        {
            // 旧方案 JSON 没有 splitter 节点，加载时修复，避免必须点一次「一键自适应」才能拖拽。
            _dockBuilder.EnsureSplitters(layout);
            // 旧 JSON 可能把 CanDrag/CanDrop 序列化成 false，加载后统一恢复。
            WorkspaceDockBuilder.EnableDragging(layout);
        }

        try
        {
            _dockBuilder.InitLayout(layout);
        }
        catch (InvalidOperationException)
        {
            // A deserialized layout may already be initialized.
        }

        // DockLayoutJson 只保存结构；运行时窗格数据按 PaneId 从 LayoutSlots 重建。
        // 必须在 InitLayout 之后绑定，否则 InitLayout 会重置 ActiveDockable。
        WorkspaceDockBuilder.BindTiles(layout, paneId =>
        {
            var slot = profile.Slots.FirstOrDefault(candidate => candidate.PaneId == paneId);
            RoomCatalog.RoomsById.TryGetValue(slot?.LiveRoomId ?? Guid.Empty, out var room);
            return new RoomTileViewModel(paneId, room)
            {
                IsDanmakuVisible = slot?.DefaultDanmakuVisible ?? false
            };
        });

        var newTiles = WorkspaceDockBuilder.EnumerateTiles(layout)
            .Where(tile => tile.HasRoom)
            .ToList();

        // 窗格集合一致时也未必能原地复用：主副屏布局与普通网格的 PaneId 集合相同，但 Dock 树拓扑不同
        // （例如 4 格均分 ↔ 1 主 3 副），复用会把主副屏方案静默套在旧网格上，
        // 同时 IsHeroLayout 仍按旧树判断。拓扑不一致必须重建，否则用户看到的是上一次的布局。
        var heroTopologyChanged = previousLayout is not null &&
            WorkspaceDockBuilder.ContainsDockId(previousLayout, HeroDockId) !=
            WorkspaceDockBuilder.ContainsDockId(layout, HeroDockId);
        // 拓扑一致时把方案里保存的比例套回现有树；比例套不上说明结构仍有差异，同样走重建。
        var reusePanes = previousLayout is not null &&
            !heroTopologyChanged &&
            WorkspaceLayoutCoordinator.HasSamePaneIds(previousLayout, layout) &&
            WorkspaceDockBuilder.TryApplyProportions(previousLayout, layout);
        var enteringFreeform = freeformDocument is not null && !IsFreeformMode;
        // 目标是自由布局且宿主结构会变化（从平铺进入，或自由方案重建）时，必须先让视图切宿主：
        // 否则翻转模式后画布立刻显现，同一个 MpvPlayerView 会被 Dock 与画布两个 ContentPresenter 争用而闪退。
        var rebuildingFreeform = freeformDocument is not null && IsFreeformMode && !reusePanes;
        if ((enteringFreeform || rebuildingFreeform) && PrepareFreeformHostAsync is { } prepareHost)
        {
            await prepareHost().ConfigureAwait(true);
        }

        IsFreeformMode = freeformDocument is not null;
        _freeformDocument = freeformDocument;

        // 两个方案的窗格集合一致时，不替换 Dock 树，直接复用原窗格和 PlayerView。
        // 这是切换方案最常见的情况，也是零黑屏的关键：控件不移动，底层 MpvContext 不断流。
        if (previousLayout is not null && reusePanes)
        {
            CancelPendingFocusResume(clearPendingStates: true);
            // 从平铺进入自由布局时宿主已切换、播放器已解绑，必须等画布挂好窗格后再统一起播。
            var startPlayersImmediately = !enteringFreeform;
            // 方案槽位理论上按 PaneId 唯一，但数据库里一旦出现重复槽位（历史数据/并发保存），
            // ToDictionary 会抛 ArgumentException 直接打断方案切换；这里收敛为每个 PaneId 取第一条。
            var slotsByPane = profile.Slots
                .GroupBy(slot => slot.PaneId)
                .ToDictionary(group => group.Key, group => group.First());
            foreach (var oldTile in WorkspaceDockBuilder.EnumerateTiles(previousLayout))
            {
                slotsByPane.TryGetValue(oldTile.PaneId, out var slot);
                RoomCatalog.RoomsById.TryGetValue(slot?.LiveRoomId ?? Guid.Empty, out var room);
                oldTile.IsDanmakuVisible = slot?.DefaultDanmakuVisible ?? false;
                if (oldTile.LiveRoomId == (room?.Id ?? Guid.Empty))
                {
                    if (startPlayersImmediately && oldTile.PlayerView is null && oldTile.HasRoom)
                    {
                        // 宿主刚从自由画布切回 Dock：旧控件已在画布侧解绑，必须重新挂载播放器。
                        _ = RunSafeAsync(() => _players.StartAsync(oldTile), "起播窗格");
                    }

                    continue;
                }

                _players.RemovePlayer(oldTile);

                if (room is null)
                {
                    oldTile.ClearRoom();
                    continue;
                }

                oldTile.Assign(room);
                if (startPlayersImmediately)
                {
                    _ = RunSafeAsync(() => _players.StartAsync(oldTile), "起播窗格");
                }
            }

            LayoutProfiles.NotifyProfileLoaded(profile);
            SetCustomLayout(profile.IsCustomLayout);
            // 复用分支不替换 Dock 树，主副屏标记必须按目标方案判断；否则「网格 → 主副屏」会被
            // 旧树判成网格（真正的拓扑差异已在 reusePanes 里拦下并走重建）。
            SetHeroLayout(WorkspaceDockBuilder.ContainsDockId(layout, HeroDockId));
            if (freeformDocument is not null)
            {
                if (enteringFreeform)
                {
                    // 画布此前为空：先按当前窗格建子项，再套自由布局文档。
                    NotifyWorkspaceTilesChanged();
                }

                FreeformApplyRequested?.Invoke(this, freeformDocument);
            }

            WireTileInteractions(previousLayout);
            var oldDimensions = WorkspaceDockBuilder.GetGridDimensions(previousLayout);
            GridRows = oldDimensions.Rows;
            GridColumns = oldDimensions.Columns;
            LayoutProfiles.MarkClean();
            // 未重建 Dock 树，但刚把方案里保存的分割比例套回模型；通知视图把可见分割条同步到新比例。
            ProportionsRestored?.Invoke(this, EventArgs.Empty);
            StatusText = LayoutLoadStatusLogic.InPlace(profile.Name, freeformDocument is not null);
            SyncDanmakuSubscriptions();
            if (enteringFreeform)
            {
                // 画布刚显现，等一轮布局让窗格视图套上模板后再起播，避免播放器控件还没挂到视觉树。
                await Task.Delay(120).ConfigureAwait(true);
                await StartWorkspacePlayersAsync().ConfigureAwait(true);
            }

            return;
        }

        var newRoomIds = newTiles.Select(tile => tile.LiveRoomId).ToList();
        var diff = LayoutDiffService.Plan(previousRoomIds, newRoomIds);

        // 窗格结构变化时无法安全搬运 OpenGL 控件（会触发 MPV_ERROR_VO_INIT_FAILED），
        // 只能完整重建；结构一致的常见切换已在上面的原地复用分支返回。
        var rebuilt = previousLayout is not null;
        if (rebuilt)
        {
            DisposePlayers(previousLayout);
        }

        _suppressLayoutTracking = true;
        Layout = layout;
        var dimensions = WorkspaceDockBuilder.GetGridDimensions(layout);
        GridRows = dimensions.Rows;
        GridColumns = dimensions.Columns;
        SetCustomLayout(profile.IsCustomLayout);
        SetHeroLayout(WorkspaceDockBuilder.ContainsDockId(layout, HeroDockId));
        if (freeformDocument is not null)
        {
            FreeformApplyRequested?.Invoke(this, freeformDocument);
        }

        // 重建分支同样要同步「已加载方案」基准：否则内部记录的仍是上一个方案，
        // 后续切换/回滚会以旧方案为基准判断是否重复加载。
        LayoutProfiles.NotifyProfileLoaded(profile);
        LayoutProfiles.MarkClean();
        _suppressLayoutTracking = false;
        AttachLayoutTracking(layout);
        WireTileInteractions(layout);
        NotifyWorkspaceSummaryChanged();

        StatusText = LayoutLoadStatusLogic.Describe(
            profile.Name,
            rebuilt,
            diff.HasChanges,
            newTiles.Count,
            transferred: 0,
            diff.Removed.Count,
            diff.Added.Count);

        await Task.Yield();
        if (enteringFreeform || rebuildingFreeform)
        {
            // 画布刚显现/重建，等一轮布局让窗格视图套上模板后再创建播放器。
            await Task.Delay(120).ConfigureAwait(true);
        }

        await StartTilesConcurrentlyAsync(newTiles.Where(tile => tile.PlayerView is null)).ConfigureAwait(true);

        SyncDanmakuSubscriptions();
    }

    private void StartHealthMonitor()
    {
        if (_healthTimer is not null)
        {
            return;
        }

        _healthTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _healthTimer.Tick += (_, _) => RefreshHealth();
        _healthTimer.Start();
    }

    private void RefreshHealth()
    {
        if (Layout is null)
        {
            return;
        }

        var samples = new List<PaneHealthSample>();
        foreach (var tile in WorkspaceDockBuilder.EnumerateTiles(Layout))
        {
            var player = tile.PlayerView;
            if (player is null)
            {
                continue;
            }

            var metrics = player.GetHealthMetrics();
            samples.Add(new PaneHealthSample(
                tile.PaneId,
                metrics.DecoderDroppedFrames + metrics.DroppedFrames,
                metrics.FramesPerSecond));
        }

        SystemStatus.UpdateHealth(samples);

        SyncRoomStatuses();
    }

    // V0.6：独立轮询主库所有房间的开播状态，避免「只有放进工作区才显示状态」。
    private void StartRoomStatusMonitor()
    {
        if (_roomStatusTimer is not null)
        {
            return;
        }

        _roomStatusTimer = new DispatcherTimer { Interval = RoomStatusPollInterval };
        _roomStatusTimer.Tick += (_, _) => _ = RunSafeAsync(() => RoomCatalog.RefreshLiveStatusesAsync(), "刷新开播状态");
        _roomStatusTimer.Start();

        // 启动后立即刷新一轮，避免首屏长时间停留在「状态未知」。
        _ = RunSafeAsync(() => RoomCatalog.RefreshLiveStatusesAsync(), "刷新开播状态");
    }

    /// <summary>
    /// 统一包装计时器回调与窗格事件中的 fire-and-forget 任务：捕获未处理异常并写入状态栏，
    /// 避免 <c>async void</c> 或未观察任务异常导致崩溃。
    /// </summary>
    internal async Task RunSafeAsync(Func<Task> action, string operationLabel)
    {
        try
        {
            await action().ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                StatusText = $"{operationLabel}失败：{ex.Message}";
            }
        }
    }

    /// <summary>把工作区已知的直播状态同步到左侧主库；从未检测过的房间保持灰色未知。</summary>
    private void SyncRoomStatuses()
    {
        if (Layout is null)
        {
            return;
        }

        foreach (var tile in WorkspaceDockBuilder.EnumerateTiles(Layout).Where(tile => tile.HasRoom))
        {
            bool? live = tile.StateText switch
            {
                RoomStatusText.Offline => false,
                RoomStatusText.PlaybackFailed => false,
                _ => tile.Status?.IsLive
            };

            if (live is not null)
            {
                RoomCatalog.RecordLiveStatus(tile.LiveRoomId, live);
            }
        }

        RoomCatalog.ApplyLiveStatuses();

        // 工作区播放状态也能提供开播信息：录制中心打开时立即套用同一套排序。
        _recordingCenter?.RefreshLiveStatuses();
    }

    private string SerializeLayout(IRootDock layout)
    {
        // 直接序列化活布局会把 Tool.Context 里的 Avalonia 控件（PlayerView）带进去，
        // 形成 MdiBounds 循环。这里复制结构并清空 Context，保留自定义的 Proportion 与拆分行列。
        var clean = _dockBuilder.CloneStructure(layout, paneId => new RoomTileViewModel(paneId, null));
        return _serializer.Serialize(clean);
    }

    private void DisposePlayers(IRootDock? layout)
    {
        CancelPendingFocusResume(clearPendingStates: true);
        if (layout is null)
        {
            return;
        }

        UnwireTileInteractions(layout);
        foreach (var tile in WorkspaceDockBuilder.EnumerateTiles(layout))
        {
            _players.RemovePlayer(tile);
        }
    }

    /// <summary>创建「默认方案」时使用的 2×2 空布局 JSON（原初始化内联逻辑）。</summary>
    private string CreateDefaultProfileLayoutJson()
    {
        var layout = _dockBuilder.CreateGrid(2, 2, paneId => new RoomTileViewModel(paneId, null));
        return SerializeLayout(layout);
    }

    // ---------------------------------------------------------------------
    // 子视图模型宿主实现：窗口级副作用（状态栏、工作区清理、播放器生命周期）
    // 仍留在主 VM，并在与抽离前相同的时机、以相同文案执行。
    // ---------------------------------------------------------------------

    void IRoomCatalogHost.SetStatus(string message) => SetStatus(message);

    void IRoomCatalogHost.MarkDirty() => MarkDirty();

    void IRoomCatalogHost.NotifyWorkspaceSummaryChanged() => NotifyWorkspaceSummaryChanged();

    void IRoomCatalogHost.RefreshRecordingCenterLiveStatuses() => _recordingCenter?.RefreshLiveStatuses();

    async Task<bool> IRoomCatalogHost.TryStopRecordingForDeleteAsync(LiveRoom room, CancellationToken ct)
    {
        if (!_services.Recordings.IsRecording(room.Id))
        {
            return true;
        }

        try
        {
            await _services.Recordings.StopAsync(room.Id, ct).ConfigureAwait(true);
            SetStatus(MainWindowStatusText.RecordingStopped(room.Alias));
            return true;
        }
        catch (Exception ex)
        {
            SetStatus(MainWindowStatusText.RecordingStopFailedCancelingDelete(ex.Message));
            return false;
        }
    }

    void IRoomCatalogHost.DetachRoomFromWorkspace(Guid roomId)
    {
        if (Layout is null)
        {
            return;
        }

        foreach (var tile in WorkspaceDockBuilder.EnumerateTiles(Layout).Where(tile => tile.LiveRoomId == roomId).ToList())
        {
            if (_focusedTile == tile)
            {
                ExitFocus();
            }

            _players.RemovePlayer(tile);
            tile.ClearRoom();
        }
    }

    Task IRoomCatalogHost.ReflowWorkspaceAsync(CancellationToken ct) => ReflowAutoAsync(ct);

    void IRoomCatalogHost.SyncDanmakuSubscriptions() => SyncDanmakuSubscriptions();

    bool? IRoomCatalogHost.TryGetActiveLiveStatus(Guid roomId)
    {
        if (_services.Recordings.IsRecording(roomId))
        {
            return true;
        }

        return _players.TryGetKnownLiveStatus(roomId);
    }

    WorkspaceLayoutSnapshot? IWorkspaceLayoutProfileHost.CaptureSnapshot()
    {
        if (Layout is null)
        {
            return null;
        }

        var dimensions = WorkspaceDockBuilder.GetGridDimensions(Layout);
        GridRows = dimensions.Rows;
        GridColumns = dimensions.Columns;
        return new WorkspaceLayoutSnapshot(
            SerializeCurrentLayout(Layout),
            WorkspaceDockBuilder.EnumerateTiles(Layout).ToList(),
            IsCustomLayout,
            IsFreeformMode);
    }

    Task IWorkspaceLayoutProfileHost.LoadProfileAsync(LayoutProfile profile) => LoadProfileAsync(profile);

    void IWorkspaceLayoutProfileHost.ClearCustomLayoutSnapshot() => ClearCustomLayoutSnapshot();

    void IWorkspaceLayoutProfileHost.SetStatus(string message) => SetStatus(message);
}
