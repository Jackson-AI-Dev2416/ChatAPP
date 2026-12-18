using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;
using System.Windows.Interop;
using System.Windows.Media;
using System.Text.Json;
using Microsoft.Win32;
using Ts3Messenger.Models;
using Ts3Messenger.Services;
using Ts3Messenger.Windows;
using Run = System.Windows.Documents.Run;
using TextElement = System.Windows.Documents.TextElement;

namespace Ts3Messenger;

public partial class MainWindow : Window
{
    private readonly Ts3ApiClient _api;
    private readonly UserMe _me;
    private readonly KeyStore _keys;
    private readonly ChatWebSocketClient _ws = new();
    private readonly OfflineStore _offline;
    private LanPeerService? _lan;
    private int _serverOnline = 1;
    private int _outboxSyncing;
    private readonly FileTransferTcpService _fileTcp = new();
    private readonly FileReceiveCoordinator _fileReceiveCoordinator = new();
    private readonly ObservableCollection<ContactVm> _contacts = new();
    private readonly ObservableCollection<ChatMessage> _messages = new();
    private ContactVm? _selected;
    private string? _currentRoomId;
    private string? _currentPeerId;
    private readonly string _serverBaseUrl;
    private bool _contactSwitchInProgress;
    private bool _suppressContactSelection;
    private ContactVm? _pendingOpenContact;
    private bool _pendingForceReload;
    private string? _renderedContactId;
    private string? _renderedRoomId;
    private int _messageLoadGeneration;
    private bool _hasMoreOlderMessages = true;
    private bool _loadingOlderMessages;
    private bool _preserveScrollFromBottom;
    private double _scrollAnchorFromBottom;
    private readonly GroupFileSendCoordinator _groupSend = new();
    private int _transferResumeGeneration;
    private const long MaxBubblePreviewImageBytes = 30L * 1024 * 1024;
    private const long MaxBubblePreviewDecodeBytes = 2L * 1024 * 1024;
    private const long MaxOpenImageBytes = 30L * 1024 * 1024;
    private readonly Dictionary<string, string> _senderFilePaths = new();
    private readonly Dictionary<string, FileSendPayload> _ephemeralSendPayloads = new();
    private readonly Dictionary<string, string> _folderSnapshotRoots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _recipientSavePaths = new();
    private readonly Dictionary<string, string> _transferLocalPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, JsonElement> _pendingFilePunches = new();
    private readonly HashSet<string> _senderTransferStarted = new();
    private readonly HashSet<string> _subscribedRooms = new(StringComparer.OrdinalIgnoreCase);
    private bool _allowRealClose;
    private bool _keepMessengerOpen;
    private bool _silentTrayStartup;
    private bool _pendingServerRecovery;
    private bool _showMainWhenRestored;
    private bool _fileDropInProgress;
    private int _historyImportStarted;
    private readonly HashSet<string> _selectedMessageIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _pendingReadIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string RoomId, string ServerId)> _serverIdsByClientId = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _retiredFileMessageIds = new(StringComparer.OrdinalIgnoreCase);
    private string? _selectionAnchorMessageId;
    private bool _messageSelectionMode;
    private DispatcherTimer? _longPressTimer;
    private ChatMessage? _longPressMessage;
    private bool _longPressActivated;
    private Point _longPressStart;
    private ChatMessage? _replyTo;
    private ChatMessage? _editingMessage;
    private readonly SemaphoreSlim _contactsRefreshGate = new(1, 1);
    private DispatcherTimer? _contactsRefreshDebounce;
    private bool _contactsRefreshWantsTransferResume;
    private DispatcherTimer? _deliveryRenderDebounce;
    private DispatcherTimer? _persistDebounce;
    private DispatcherTimer? _lanPresenceDebounce;
    private readonly Dictionary<string, int> _punchWatchGeneration = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _punchWatchRooms = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _transferRoomIds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CancellationTokenSource> _senderTransferCts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, CancellationTokenSource> _recipientReceiveCts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _userCancelledTransfers = new(StringComparer.OrdinalIgnoreCase);
    private readonly TransferStateStore _transferStore = new();
    private readonly HashSet<string> _deliveredMarked = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, long> _transferSizes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<string>> _transferRecipients = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _transferViewerStatus = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Host, int Port)> _senderListenEndpoints = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _notifiedTransfers = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _seenIncomingMessageKeys = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, DateTime> _unreadHoldUntil = new(StringComparer.OrdinalIgnoreCase);
    private DateTime _lastBackgroundTransferResumeUtc = DateTime.MinValue;
    private static readonly TimeSpan BackgroundTransferResumeCooldown = TimeSpan.FromMinutes(10);

    public MainWindow(string serverBaseUrl, Ts3ApiClient api, UserMe me, KeyStore keys)
    {
        InitializeComponent();
        AppIcon.ApplyToWindow(this);
        _api = api;
        _me = me;
        _keys = keys;
        _offline = new OfflineStore(me.id);
        _serverBaseUrl = serverBaseUrl;
        Title = $"{AppVersion.ProductTitle} — {me.login_id}";
        MyIdText.Text = me.login_id;
        MyIpText.Text = FileTransferTcpService.PickLanAddress();
        MyAvatarText.Text = AvatarPalette.Initial(me.login_id);
        MyAvatar.Background = AvatarPalette.For(me.id);
        ContactList.ItemsSource = _contacts;
        MessageList.BindRow = BindMessageRow;
        MessageList.UnbindRow = UnbindMessageRow;
        MessageList.ItemsSource = _messages;
        ContactList.IsSynchronizedWithCurrentItem = false;
        CollectionViewSource.GetDefaultView(_contacts).Filter = MatchesContactSearch;
        UpdateThemeGlyph();
        ThemeService.Changed += OnThemeChanged;
        Closed += (_, _) => ThemeService.Changed -= OnThemeChanged;
        ComposeBox.TextChanged += (_, _) => UpdateComposePlaceholder();
        ComposeBox.Document.SetResourceReference(TextElement.ForegroundProperty, "TextPrimaryBrush");
        DataObject.AddPastingHandler(ComposeBox, OnComposePasting);
        SourceInitialized += OnSourceInitialized;
        Loaded += OnMainWindowLoaded;
        Activated += (_, _) => _ = MarkCurrentRoomReadIfViewingAsync();
        IsVisibleChanged += (_, _) =>
        {
            UpdateTrayAttention();
            if (!IsVisible)
                return;
            _ = MarkCurrentRoomReadIfViewingAsync();
            _ = Dispatcher.InvokeAsync(async () => await RecoverRoomTransfersAsync());
        };
        StateChanged += (_, _) =>
        {
            UpdateTrayAttention();
            _ = MarkCurrentRoomReadIfViewingAsync();
        };
        Closing += OnWindowClosing;
        Closed += OnMainWindowClosed;
        _fileTcp.Progress += OnFileProgress;
        EmojiPickerControl.EmojiSelected += OnEmojiPicked;
        PreviewMouseDown += OnWindowPreviewMouseDown;
        Deactivated += (_, _) => EmojiPopup.IsOpen = false;
        PreviewKeyDown += OnWindowPreviewKeyDown;
        ComposeBox.PreviewKeyDown += OnComposePreviewKeyDown;
        ComposePanel.PreviewMouseDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject src && !IsDescendantOf(ComposeBox, src))
                return;
            if (!ComposeBox.IsFocused)
                ComposeBox.Focus();
        };
        ComposeBox.FontSize = AppTypography.Compose;
        WireFileDropTarget(ComposePanel);
        WireFileDropTarget(ChatAreaBorder);
    }

    private void WireFileDropTarget(UIElement element)
    {
        element.AllowDrop = true;
        element.PreviewDragOver += OnFileDragOver;
        element.PreviewDrop += OnFileDrop;
    }

    private static bool TryGetDroppedPaths(IDataObject data, out string[] paths)
    {
        paths = Array.Empty<string>();
        if (!data.GetDataPresent(DataFormats.FileDrop))
            return false;
        var rawObj = data.GetData(DataFormats.FileDrop, autoConvert: true);
        if (rawObj is not string[] raw || raw.Length == 0)
            return false;
        paths = raw.Where(p => !string.IsNullOrWhiteSpace(p)).ToArray();
        return paths.Length > 0;
    }

    private void OnFileDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnFileDrop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (_fileDropInProgress)
            return;
        if (!TryGetDroppedPaths(e.Data, out var paths))
            return;

        if (_currentRoomId == null)
        {
            AppDialog.Show("Select a chat before dropping files.", "TS3 Messenger",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _fileDropInProgress = true;
        try
        {
            await PromptAndSendFilesFromPathsAsync(paths);
        }
        catch (Exception ex)
        {
            AppDialog.Show(UserErrorMessages.ForUi(ex, "file transfer"), "TS3 Messenger",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            _fileDropInProgress = false;
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;
        if (!_messageSelectionMode && _selectedMessageIds.Count == 0)
            return;
        e.Handled = true;
        ClearMessageSelection();
    }

    private void OnComposePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!IsEnterKey(e))
            return;
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0)
            return;

        if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
        {
            e.Handled = true;
            ComposeInputHelper.InsertLineBreak(ComposeBox);
            UpdateComposePlaceholder();
            return;
        }

        e.Handled = true;
        _ = Dispatcher.BeginInvoke(SendCurrentAsync, DispatcherPriority.Input);
    }

    private static bool IsEnterKey(KeyEventArgs e)
    {
        if (e.Key is Key.Enter or Key.Return)
            return true;
        if (e.Key == Key.ImeProcessed &&
            e.ImeProcessedKey is Key.Enter or Key.Return)
            return true;
        return e.Key == Key.System && e.SystemKey is Key.Enter or Key.Return;
    }

    private void OnWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!EmojiPopup.IsOpen) return;
        if (IsDescendantOf(EmojiButton, e.OriginalSource as DependencyObject)) return;
        if (IsDescendantOf(EmojiPickerControl, e.OriginalSource as DependencyObject)) return;
        EmojiPopup.IsOpen = false;
    }

    private static bool IsDescendantOf(DependencyObject root, DependencyObject? node)
    {
        while (node != null)
        {
            if (node == root) return true;
            node = GetParentObject(node);
        }
        return false;
    }

    private static DependencyObject? GetParentObject(DependencyObject node)
    {
        if (node is Visual)
            return VisualTreeHelper.GetParent(node);
        if (node is FrameworkContentElement contentElement)
            return contentElement.Parent;
        return LogicalTreeHelper.GetParent(node);
    }

    public void EnableSilentTrayStartup() => _silentTrayStartup = true;

    public void PrepareHiddenTrayStart()
    {
        ShowActivated = false;
        ShowInTaskbar = false;
        Opacity = 0;
    }

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        if (!_silentTrayStartup)
            return;
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
            ShowWindow(hwnd, SwHide);
    }

    private const int SwHide = 0;

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    public void ShowFromTray()
    {
        Opacity = 1;
        ShowInTaskbar = true;
        ShowActivated = true;
        if (!IsVisible)
            Show();
        Activate();
    }

    private async void OnMainWindowClosed(object? sender, EventArgs e)
    {
        var resumeAfterServerLoss = _pendingServerRecovery;
        var showWhenRestored = _showMainWhenRestored;
        _pendingServerRecovery = false;
        if (_lan != null)
            await _lan.DisposeAsync();
        _lan = null;
        await _ws.DisposeAsync();
        if (!resumeAfterServerLoss || TrayApplicationService.Instance.ExitRequested)
            return;
        _ = Dispatcher.BeginInvoke(() =>
        {
            if (TrayApplicationService.Instance.ExitRequested)
                return;
            if (showWhenRestored)
                SessionBootstrap.ShowLoginWindow(retryUntilServerReturns: true);
            else
                BackgroundSignInService.Instance.BeginServerRecovery(showMainWindowWhenRestored: false);
        });
    }

    private async void OnMainWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (_silentTrayStartup)
        {
            ShowInTaskbar = false;
            Opacity = 0;
            Hide();
        }

        try
        {
            await BootstrapAsync(_serverBaseUrl);
            ScreenHelperLauncher.EnsureRunning();
            MessengerUpdateService.CheckForUpdatesAsync(_serverBaseUrl);
            _silentTrayStartup = false;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"메인 창 초기화 실패: {ex}");
            if (_silentTrayStartup)
            {
                _silentTrayStartup = false;
                PrepareForRealClose();
                Close();
                return;
            }

            AppDialog.Show(
                UserErrorMessages.ForUi(ex, "main window"),
                "TS3 Messenger",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private async Task BootstrapAsync(string serverBaseUrl)
    {
        await ChatTimestamps.TryLoadFromServerAsync(_api);
        try
        {
            await _api.PutPublicKeyAsync(_keys.ExportPublicKeySpkiB64());
        }
        catch (Exception ex)
        {
            AppLog.Warn($"공개키 등록 실패: {ex.Message}");
        }

        var wsUri = new Uri(serverBaseUrl.Replace("https://", "wss://").Replace("http://", "ws://").TrimEnd('/') + "/api/v1/ws/chat");
        _ws.OnEvent += HandleWsEvent;
        _ws.OnReconnected += OnChatWebSocketReconnected;
        _ws.OnServerLost += OnServerLost;
        _lan = new LanPeerService(_me);
        _lan.PacketReceived += OnLanPacket;
        _lan.PeersChanged += OnLanPeersChanged;
        await _lan.StartAsync();
        await _ws.ConnectAsync(wsUri, _api.CookieHeader);
        await RefreshContactsAsync();
        await ApplyClientSyncAsync();
        await ImportMissingServerHistoryOnceAsync();
        await LoadFirstAddressBookChatAsync();
    }

    private void OnChatWebSocketReconnected() =>
        _ = Dispatcher.InvokeAsync(async () =>
        {
            Interlocked.Exchange(ref _serverOnline, 1);
            TrayApplicationService.Instance.SetTrayStatus(null);
            BackgroundSignInService.Instance.StopRecovery();
            foreach (var roomId in _subscribedRooms.ToArray())
                await _ws.SubscribeAsync(roomId);
            await RefreshContactsAsync(scheduleTransferResume: true);
            await SyncOutboxAsync();
            await ApplyClientSyncAsync();
            await ImportMissingServerHistoryOnceAsync();
            if (_currentRoomId != null)
                await RecoverRoomTransfersAsync();
        });

    /// <summary>After <see cref="SessionBootstrap.TrySignInAsync"/> while the chat window is already open.</summary>
    public async Task<bool> ApplyServerSessionAsync(SignInSuccess success)
    {
        var saved = SessionCookieStore.Load();
        if (saved == null || string.IsNullOrWhiteSpace(saved.SessionCookie))
            return false;

        _api.RestoreCookies(saved.SessionCookie, saved.CsrfCookie);
        try
        {
            await _api.MeAsync();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"세션 복구 확인 실패: {ex.Message}");
            return false;
        }

        Interlocked.Exchange(ref _serverOnline, 1);
        Interlocked.Exchange(ref _serverLostHandled, 0);
        _ws.SetCookieHeader(_api.CookieHeader);
        _ws.RequestReconnect();
        TrayApplicationService.Instance.SetTrayStatus(null);

        await SyncOutboxAsync();
        await RefreshContactsAsync(scheduleTransferResume: true);
        await ApplyClientSyncAsync();
        await ImportMissingServerHistoryOnceAsync();
        foreach (var roomId in _subscribedRooms.ToArray())
            await _ws.SubscribeAsync(roomId);

        AppLog.Info("서버 복구: HTTP 세션·아웃박스 동기화");
        return true;
    }

    private async Task RefreshContactsAsync(bool scheduleTransferResume = true)
    {
        await _contactsRefreshGate.WaitAsync();
        try
        {
            await RefreshContactsCoreAsync(scheduleTransferResume);
        }
        finally
        {
            _contactsRefreshGate.Release();
        }
    }

  private void ScheduleDebouncedContactsRefresh(bool scheduleTransferResume = false)
    {
        _contactsRefreshWantsTransferResume |= scheduleTransferResume;
        _contactsRefreshDebounce ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _contactsRefreshDebounce.Tick -= OnContactsRefreshDebounceTick;
        _contactsRefreshDebounce.Tick += OnContactsRefreshDebounceTick;
        _contactsRefreshDebounce.Stop();
        _contactsRefreshDebounce.Start();
    }

    private void OnContactsRefreshDebounceTick(object? sender, EventArgs e)
    {
        _contactsRefreshDebounce?.Stop();
        var resume = _contactsRefreshWantsTransferResume;
        _contactsRefreshWantsTransferResume = false;
        _ = Dispatcher.InvokeAsync(async () => await RefreshContactsAsync(resume));
    }

    private void ApplyServerPresenceFromWs(JsonElement ev)
    {
        var online = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (ev.TryGetProperty("online_user_ids", out var ids))
        {
            foreach (var el in ids.EnumerateArray())
            {
                var id = el.GetString();
                if (!string.IsNullOrEmpty(id))
                    online.Add(ChatIds.NormalizeUserId(id));
            }
        }

        Dictionary<string, string>? lanByUser = null;
        if (ev.TryGetProperty("lan_ips", out var lanObj) && lanObj.ValueKind == JsonValueKind.Object)
        {
            lanByUser = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var prop in lanObj.EnumerateObject())
                lanByUser[ChatIds.NormalizeUserId(prop.Name)] = prop.Value.GetString() ?? "";
        }

        foreach (var contact in _contacts)
        {
            if (contact.IsGroup)
                continue;
            var norm = ChatIds.NormalizeUserId(contact.Id);
            contact.Online = online.Contains(norm);
            if (lanByUser != null && lanByUser.TryGetValue(norm, out var ip) && !string.IsNullOrWhiteSpace(ip))
                contact.LanIp = ip;
        }

        ApplyLanPresenceToContacts();
    }

    private void ScheduleRenderMessages()
    {
        _deliveryRenderDebounce ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        _deliveryRenderDebounce.Tick -= OnDeliveryRenderDebounceTick;
        _deliveryRenderDebounce.Tick += OnDeliveryRenderDebounceTick;
        _deliveryRenderDebounce.Stop();
        _deliveryRenderDebounce.Start();
    }

    private void OnDeliveryRenderDebounceTick(object? sender, EventArgs e)
    {
        _deliveryRenderDebounce?.Stop();
        RenderMessages();
    }

    private async Task RefreshContactsCoreAsync(bool scheduleTransferResume = true)
    {
        List<ContactItem> rows;
        List<RoomItem>? rooms = null;
        try
        {
            rows = await _api.ContactsAsync();
            try
            {
                rooms = await _api.RoomsAsync();
            }
            catch (Exception ex)
            {
                AppLog.Warn($"방 목록 실패: {ex.Message}");
            }

            _offline.SaveSnapshot(new DirectorySnapshot
            {
                Me = _me,
                Contacts = rows,
                Rooms = rooms ?? [],
            });
            if (rooms != null)
                _ = CacheGroupMembersAsync(rooms);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"주소록 갱신 실패: {ex.Message}");
            var snap = _offline.LoadSnapshot();
            if (snap == null)
                return;
            rows = snap.Contacts;
            rooms = snap.Rooms;
        }

        var selectedPeerId = _currentPeerId ?? _selected?.Id;
        _suppressContactSelection = true;
        try
        {
            SyncContactsFromApi(rows);
            if (rooms != null)
                SyncGroups(rooms);
            ApplyLanPresenceToContacts();

            ContactVm? keep = null;
            if (!string.IsNullOrEmpty(selectedPeerId))
            {
                var normalized = ChatIds.NormalizeUserId(selectedPeerId);
                keep = _contacts.FirstOrDefault(c => ChatIds.NormalizeUserId(c.Id) == normalized);
            }
            SelectContactSilently(keep);
        }
        finally
        {
            _suppressContactSelection = false;
        }

        await SubscribeToContactRoomsAsync(rows);
        RestoreContactListSelection(_selected);
        UpdateTaskbarBadge();
        if (scheduleTransferResume)
            ScheduleBackgroundTransferResume(rows, rooms, force: true);
    }

    private async Task LoadFirstAddressBookChatAsync()
    {
        if (_contacts.Count == 0)
            return;
        var vm = _contacts[0];
        if (IsChatRenderedFor(vm))
            return;

        SelectContactSilently(vm);
        AppLog.Info($"주소록 첫 대화 열기: {vm.LoginId} room={vm.DirectRoomId ?? "(없음)"}");
        await OpenContactChatAsync(vm, forceReload: true);
    }

    private void SyncContactsFromApi(List<ContactItem> rows)
    {
        var incomingIds = new HashSet<string>(
            rows.Select(c => ChatIds.NormalizeUserId(c.Id)),
            StringComparer.OrdinalIgnoreCase);
        for (var i = _contacts.Count - 1; i >= 0; i--)
        {
            var id = ChatIds.NormalizeUserId(_contacts[i].Id);
            if (!incomingIds.Contains(id) && !_contacts[i].IsGroup)
                _contacts.RemoveAt(i);
        }

        foreach (var c in rows)
        {
            var norm = ChatIds.NormalizeUserId(c.Id);
            var vm = _contacts.FirstOrDefault(x => ChatIds.NormalizeUserId(x.Id) == norm);
            if (vm == null)
            {
                _contacts.Add(ContactVm.From(c));
                continue;
            }

            vm.ApplyFrom(c);
            ApplyServerUnread(vm, c.UnreadCount);
        }

        SortContactsByRecency();
    }

    private async Task CacheGroupMembersAsync(List<RoomItem> rooms)
    {
        foreach (var room in rooms.Where(r =>
                     string.Equals(r.RoomType, "group", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                var members = await _api.RoomMembersAsync(room.Id);
                _offline.SaveMembers(room.Id, members);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"그룹 멤버 캐시 실패: {ex.Message}");
            }
        }
    }

    private void SyncGroups(List<RoomItem> rooms)
    {
        var groups = rooms
            .Where(r => string.Equals(r.RoomType, "group", StringComparison.OrdinalIgnoreCase))
            .ToList();
        var ids = new HashSet<string>(
            groups.Select(g => GroupContactId(g.Id)),
            StringComparer.OrdinalIgnoreCase);
        for (var i = _contacts.Count - 1; i >= 0; i--)
        {
            if (_contacts[i].IsGroup && !ids.Contains(_contacts[i].Id))
                _contacts.RemoveAt(i);
        }

        foreach (var room in groups)
        {
            var id = GroupContactId(room.Id);
            var vm = _contacts.FirstOrDefault(c => c.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
            if (vm == null)
            {
                vm = ContactVm.ForGroup(room);
                vm.LoginId = GroupDisplayName(room);
                vm.CanDeleteGroup = IsGroupCreator(room.CreatedByUserId);
                _contacts.Add(vm);
                continue;
            }

            vm.LoginId = GroupDisplayName(room);
            vm.DirectRoomId = ChatIds.NormalizeRoomId(room.Id);
            vm.CanDeleteGroup = IsGroupCreator(room.CreatedByUserId);
            ApplyServerUnread(vm, room.UnreadCount);
            vm.ApplyServerPreview(room.LastMessagePreview, room.LastMessageAt, room.LastMessageMine);
        }

        SortContactsByRecency();
    }

    private static string GroupContactId(string roomId) => "group:" + ChatIds.NormalizeRoomId(roomId);

    private bool IsGroupCreator(string? userId) =>
        !string.IsNullOrEmpty(userId)
        && ChatIds.NormalizeUserId(userId) == ChatIds.NormalizeUserId(_me.id);

    private string GroupDisplayName(RoomItem room)
    {
        var name = string.IsNullOrWhiteSpace(room.Name) ? "Group" : room.Name.Trim();
        var creator = CreatorLoginId(room.CreatedByUserId);
        return string.IsNullOrEmpty(creator) ? name : $"{name} ({creator})";
    }

    private string CreatorLoginId(string? userId)
    {
        if (string.IsNullOrWhiteSpace(userId))
            return "";
        var norm = ChatIds.NormalizeUserId(userId);
        if (norm == ChatIds.NormalizeUserId(_me.id))
            return _me.login_id;
        var contact = _contacts.FirstOrDefault(c =>
            !c.IsGroup && ChatIds.NormalizeUserId(c.Id) == norm);
        return string.IsNullOrWhiteSpace(contact?.LoginId) ? "" : contact.LoginId;
    }

    private async Task DeleteCurrentGroupAsync()
    {
        if (_selected?.CanDeleteGroup != true || string.IsNullOrEmpty(_currentRoomId))
            return;
        if (AppDialog.Show(
                "Delete this group for every member?",
                "Delete group",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return;
        var roomId = _currentRoomId;
        try
        {
            await _api.DeleteGroupAsync(roomId);
        }
        catch (Exception ex)
        {
            AppDialog.Show(UserErrorMessages.ForUi(ex, "delete group"), "Delete group",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        RemoveGroupLocally(roomId);
    }

    private void RemoveGroupLocally(string roomId)
    {
        if (string.IsNullOrWhiteSpace(roomId))
            return;
        var id = GroupContactId(roomId);
        var vm = _contacts.FirstOrDefault(c => c.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (vm != null)
            _contacts.Remove(vm);
        if (ChatIds.NormalizeRoomId(_currentRoomId ?? "") == ChatIds.NormalizeRoomId(roomId))
            ShowEmptyChat();
    }

    private void ShowEmptyChat()
    {
        _selected = null;
        _currentRoomId = null;
        _currentPeerId = null;
        _pendingOpenContact = null;
        _pendingForceReload = false;
        _renderedContactId = null;
        _renderedRoomId = null;
        _messageLoadGeneration++;
        FlushPersistCurrentRoomMessages();
        _messages.Clear();
        ContactList.SelectedItem = null;
        ChatHeader.Visibility = Visibility.Collapsed;
        ComposePanel.Visibility = Visibility.Collapsed;
        EmptyStatePanel.Visibility = Visibility.Visible;
        GroupMembersPopup.IsOpen = false;
        RenderMessages();
    }

    private async void OnGroupTitleClick(object sender, MouseButtonEventArgs e)
    {
        if (_selected?.IsGroup != true || string.IsNullOrEmpty(_currentRoomId))
            return;
        List<RoomMemberItem> members;
        try
        {
            members = await _api.RoomMembersAsync(_currentRoomId);
            _offline.SaveMembers(_currentRoomId, members);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"그룹 멤버 조회 실패: {ex.Message}");
            members = _offline.LoadMembers(_currentRoomId);
            if (members.Count == 0)
                return;
        }

        GroupMembersPanel.Children.Clear();
        GroupMembersPanel.Children.Add(new TextBlock
        {
            Text = "Members",
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 8),
            Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush"),
        });
        foreach (var member in members.OrderBy(m => m.LoginId, StringComparer.OrdinalIgnoreCase))
        {
            var norm = ChatIds.NormalizeUserId(member.UserId);
            var mine = norm == ChatIds.NormalizeUserId(_me.id);
            var contact = _contacts.FirstOrDefault(c => !c.IsGroup && ChatIds.NormalizeUserId(c.Id) == norm);
            var online = mine || contact?.Online == true;
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 3) };
            row.Children.Add(new System.Windows.Shapes.Ellipse
            {
                Width = 8,
                Height = 8,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Fill = (System.Windows.Media.Brush)FindResource(online ? "SuccessBrush" : "TextSubtleBrush"),
            });
            row.Children.Add(new TextBlock
            {
                Text = mine ? $"{member.LoginId} (you)" : member.LoginId,
                Foreground = (System.Windows.Media.Brush)FindResource("TextPrimaryBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
            GroupMembersPanel.Children.Add(row);
        }

        GroupMembersPopup.IsOpen = true;
        e.Handled = true;
    }

    private static bool SameContactId(string? left, string? right) =>
        !string.IsNullOrEmpty(left)
        && !string.IsNullOrEmpty(right)
        && left.Equals(right, StringComparison.OrdinalIgnoreCase);

    private void SelectContactSilently(ContactVm? vm)
    {
        _selected = vm;
        RestoreContactListSelection(vm);
    }

    private void RestoreContactListSelection(ContactVm? keep)
    {
        if (keep == null || !_contacts.Contains(keep))
            return;
        if (ReferenceEquals(ContactList.SelectedItem, keep))
            return;
        var suppressWas = _suppressContactSelection;
        _suppressContactSelection = true;
        try
        {
            ContactList.SelectedItem = keep;
        }
        finally
        {
            _suppressContactSelection = suppressWas;
        }
    }

    private void SortContactsByRecency()
    {
        var keep = _selected;
        var suppressWas = _suppressContactSelection;
        _suppressContactSelection = true;
        try
        {
            var ordered = _contacts
                .Select((contact, index) => (contact, index))
                .OrderBy(x => x.contact.PreviewAt.HasValue ? 0 : 1)
                .ThenByDescending(x => x.contact.PreviewAt ?? DateTime.MinValue)
                .ThenBy(x => x.contact.LoginId, StringComparer.OrdinalIgnoreCase)
                .ThenBy(x => x.index)
                .Select(x => x.contact)
                .ToList();
            for (var target = 0; target < ordered.Count; target++)
            {
                var current = _contacts.IndexOf(ordered[target]);
                if (current >= 0 && current != target)
                    _contacts.Move(current, target);
            }

            if (keep != null && _contacts.Contains(keep))
                ContactList.SelectedItem = keep;
        }
        finally
        {
            _suppressContactSelection = suppressWas;
        }
    }

    private async Task SubscribeToContactRoomsAsync(IEnumerable<ContactItem> rows)
    {
        foreach (var c in rows)
        {
            if (string.IsNullOrWhiteSpace(c.DirectRoomId))
                continue;
            var roomId = ChatIds.NormalizeRoomId(c.DirectRoomId);
            if (!_subscribedRooms.Add(roomId))
                continue;
            await _ws.SubscribeAsync(roomId);
        }
    }

    public async Task TryOpenPendingPeerFromNotificationAsync()
    {
        var peerId = TrayApplicationService.Instance.TakePendingPeerId();
        if (string.IsNullOrEmpty(peerId))
            return;
        await OpenPeerChatAsync(peerId);
    }

    private async Task OpenPeerChatAsync(string peerId)
    {
        var normalized = ChatIds.NormalizeUserId(peerId);
        var vm = _contacts.FirstOrDefault(c => ChatIds.NormalizeUserId(c.Id) == normalized);
        if (vm == null)
        {
            await RefreshContactsAsync();
            vm = _contacts.FirstOrDefault(c => ChatIds.NormalizeUserId(c.Id) == normalized);
        }

        if (vm == null)
            return;

        if (!MatchesContactSearch(vm))
            ContactSearchBox.Text = "";
        SelectContactSilently(vm);
        await OpenContactChatAsync(vm);
    }

    private bool _contactFilterRefreshing;

    private bool MatchesContactSearch(object item)
    {
        var query = ContactSearchBox?.Text.Trim() ?? "";
        return query.Length == 0
               || item is ContactVm c && c.LoginId.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private void OnSearchFieldClick(object sender, MouseButtonEventArgs e)
    {
        if (!ContactSearchBox.IsKeyboardFocused)
            ContactSearchBox.Focus();
    }

    private void OnChatListMenu(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            PlacementTarget = ChatListMenuButton,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };
        var group = new MenuItem { Header = "New Group" };
        group.Click += async (_, _) => await CreateGroupAsync();
        var multi = new MenuItem { Header = "Multi message" };
        multi.Click += (_, _) => StartMultiMessage();
        menu.Items.Add(group);
        menu.Items.Add(multi);
        menu.IsOpen = true;
    }

    private List<PickPerson> AddressBookPeople() =>
        _contacts.Where(c => !c.IsGroup)
            .Select(c => new PickPerson { Id = c.Id, LoginId = c.LoginId })
            .ToList();

    private async Task CreateGroupAsync()
    {
        var nameWindow = new GroupNameWindow { Owner = this };
        if (nameWindow.ShowDialog() != true)
            return;
        var pick = new PeerPickWindow(AddressBookPeople(), "Add members", "Create") { Owner = this };
        if (pick.ShowDialog() != true)
            return;
        try
        {
            var created = await _api.CreateGroupAsync(nameWindow.GroupName, pick.SelectedIds);
            var members = pick.SelectedIds
                .Select(id => new RoomMemberItem { UserId = id, LoginId = LookupContactLoginId(id) })
                .ToList();
            members.Add(new RoomMemberItem { UserId = _me.id, LoginId = _me.login_id });
            _offline.SaveMembers(created.Id, members);
            await RefreshContactsAsync();
            NoteGroupCreated(created.Id, _me.login_id);
            var vm = _contacts.FirstOrDefault(c => c.Id.Equals(GroupContactId(created.Id), StringComparison.OrdinalIgnoreCase));
            if (vm != null)
            {
                SelectContactSilently(vm);
                await OpenContactChatAsync(vm);
            }
        }
        catch (Exception ex)
        {
            AppDialog.Show(UserErrorMessages.ForUi(ex, "create group"), "New Group",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void StartMultiMessage()
    {
        var pick = new PeerPickWindow(AddressBookPeople(), "Multi message", "Select") { Owner = this };
        if (pick.ShowDialog() != true)
            return;
        var ids = pick.SelectedIds.ToList();
        var names = ids.Select(LookupContactLoginId).ToList();
        var summary = names.Count <= 4
            ? string.Join(", ", names)
            : string.Join(", ", names.Take(4)) + $" and {names.Count - 4} more";
        var compose = new MultiComposeWindow($"To {ids.Count}: {summary}");
        compose.SendTextAsync += async text =>
        {
            compose.SetBusy(true, "Sending...");
            var status = await FanOutTextAsync(ids, text);
            compose.SetBusy(false, status);
        };
        compose.SendFilesAsync += async () =>
        {
            var picker = new Windows.FileFolderPickerWindow { Owner = compose };
            if (picker.ShowDialog() != true || picker.SelectedPaths.Count == 0)
                return;
            await PromptAndFanOutFilesAsync(compose, ids, picker.SelectedPaths);
        };
        compose.SendDroppedFilesAsync += async paths =>
        {
            await PromptAndFanOutFilesAsync(compose, ids, paths);
        };
        compose.SendSnapshotAsync += async () =>
        {
            compose.Hide();
            var path = await CaptureSnapshotFileAsync();
            compose.Show();
            compose.Activate();
            if (string.IsNullOrEmpty(path))
                return;
            compose.SetBusy(true, "Sending snapshot...");
            var status = await FanOutSnapshotAsync(ids, path);
            compose.SetBusy(false, status);
        };
        compose.Owner = this;
        compose.ShowInTaskbar = false;
        compose.Closing += (_, _) => _keepMessengerOpen = true;
        compose.Closed += (_, _) =>
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _keepMessengerOpen = false;
                if (!IsVisible)
                    Show();
                if (WindowState == WindowState.Minimized)
                    WindowState = WindowState.Normal;
                Activate();
            }));
        };
        compose.Show();
    }

    private async Task PromptAndFanOutFilesAsync(
        MultiComposeWindow compose,
        IReadOnlyList<string> userIds,
        IEnumerable<string> paths)
    {
        OutgoingBundle bundle;
        try
        {
            bundle = await FileSendPlanner.FromPathsAsync(paths);
        }
        catch (FileSendPlanException ex)
        {
            AppDialog.Show(ex.Message, "Multi message", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        catch (Exception ex)
        {
            AppDialog.Show(UserErrorMessages.ForUi(ex, "file preparation"), "Multi message",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (bundle.TotalSize > FileTransferLimits.MaxFileSizeBytes)
        {
            AppDialog.Show($"Too large to send (max {FileTransferLimits.MaxFileSizeLabel} in total).",
                "Multi message", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var confirm = new FileSendConfirmWindow(bundle) { Owner = compose };
        if (confirm.ShowDialog() != true)
            return;

        compose.SetBusy(true, "Sending files...");
        var status = await FanOutFilesAsync(userIds, bundle, confirm.Caption);
        compose.SetBusy(false, status);
    }

    private async Task<string> EnsureDirectRoomAsync(string userId)
    {
        var norm = ChatIds.NormalizeUserId(userId);
        var contact = _contacts.FirstOrDefault(c => !c.IsGroup && ChatIds.NormalizeUserId(c.Id) == norm);
        if (!string.IsNullOrEmpty(contact?.DirectRoomId))
        {
            var existing = ChatIds.NormalizeRoomId(contact.DirectRoomId);
            await EnsureRoomSubscribedAsync(existing);
            return existing;
        }

        try
        {
            var room = ChatIds.NormalizeRoomId(await _api.CreateDirectRoomAsync(norm));
            if (contact != null)
                contact.DirectRoomId = room;
            await EnsureRoomSubscribedAsync(room);
            return room;
        }
        catch (Exception ex) when (IsServerUnreachable())
        {
            throw new InvalidOperationException("Server connection failed", ex);
        }
    }

    private async Task<string> FanOutTextAsync(IReadOnlyList<string> userIds, string text)
    {
        AppLog.Info($"여러 명 메시지 시작: {userIds.Count}명");
        var failed = new List<string>();
        var pending = new List<(string userId, string room, string clientId, string? lanIp)>();
        foreach (var id in userIds)
        {
            try
            {
                var room = await EnsureDirectRoomAsync(id);
                pending.Add((id, room, Guid.NewGuid().ToString("N"), FallbackLanIp(id)));
            }
            catch (Exception ex)
            {
                AppLog.Warn($"여러 명 메시지 실패 ({id}): {ex.Message}");
                failed.Add(LookupContactLoginId(id));
            }
        }

        var sentAt = DateTime.UtcNow;
        var posted = await Task.Run(async () =>
        {
            var rows = new List<(string userId, string room, string clientId, string? lanIp, Ts3ApiClient.JsonMsg saved)>();
            foreach (var item in pending)
            {
                Ts3ApiClient.JsonMsg? saved = null;
                if (IsHttpApiAvailable())
                {
                    try
                    {
                        saved = await _api.PostMessageAsync(item.room, text, item.clientId, sentAt).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        AppLog.Warn($"여러 명 HTTP 실패 ({item.userId}): {ex.Message}");
                    }
                }

                saved ??= new Ts3ApiClient.JsonMsg
                {
                    id = item.clientId,
                    room_id = item.room,
                    sender_user_id = _me.id,
                    body = text,
                    client_message_id = item.clientId,
                    sent_at = sentAt,
                };

                if (saved.id == item.clientId)
                {
                    _offline.Enqueue(new OfflineOutboxItem
                    {
                        Kind = "message",
                        RoomId = item.room,
                        ClientMessageId = item.clientId,
                        SenderUserId = _me.id,
                        Body = text,
                        SentAt = ChatTimestamps.NormalizeUtc(saved.sent_at),
                    });
                }

                rows.Add((item.userId, item.room, item.clientId, item.lanIp, saved));
            }

            return rows;
        }).ConfigureAwait(true);

        foreach (var row in posted)
        {
            try
            {
                ApplyFanOutLocalState(row.room, text, row.clientId, row.saved);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"여러 명 로컬 반영 실패 ({row.userId}): {ex.Message}");
                failed.Add(LookupContactLoginId(row.userId));
            }
        }

        SortContactsByRecency();

        if (_lan != null)
        {
            var lanRows = posted.Where(r => r.saved.id == r.clientId).ToList();
            if (lanRows.Count > 0)
            {
                var meId = _me.id;
                var lan = _lan;
                _ = Task.Run(async () =>
                {
                    foreach (var row in lanRows)
                    {
                        try
                        {
                            await lan.SendToUsersAsync(
                                [ChatIds.NormalizeUserId(row.userId)],
                                new LanEnvelope
                                {
                                    Type = "chat",
                                    RoomId = row.room,
                                    SenderUserId = meId,
                                    ClientMessageId = row.clientId,
                                    Body = text,
                                    SentAt = ChatTimestamps.NormalizeUtc(row.saved.sent_at),
                                },
                                row.lanIp).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            AppLog.Warn($"여러 명 LAN 실패 ({row.userId}): {ex.Message}");
                        }
                    }
                });
            }
        }

        var distinctFailed = failed.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        AppLog.Info($"여러 명 메시지 완료: 전송 {userIds.Count - distinctFailed.Count}/{userIds.Count}");
        return distinctFailed.Count == 0
            ? $"Sent to {userIds.Count}."
            : "Could not send to " + string.Join(", ", distinctFailed);
    }

    private void ApplyFanOutLocalState(string room, string body, string clientId, Ts3ApiClient.JsonMsg saved)
    {
        SetLocalContactPreview(
            room,
            body,
            ChatTimestamps.NormalizeUtc(saved.sent_at),
            mine: true,
            sortAfter: false);
        var cached = _offline.LoadRoomMessages(room);
        if (cached.Any(m => m.Id == saved.id || m.ClientMessageId == clientId))
            return;
        cached.Add(new ChatMessage
        {
            Id = saved.id,
            RoomId = room,
            SenderUserId = saved.sender_user_id,
            ClientMessageId = clientId,
            Body = body,
            PlainText = body,
            SentAt = ChatTimestamps.NormalizeUtc(saved.sent_at),
            IsMine = true,
            DeliveryState = MessageDeliveryState.Sent,
        });
        _offline.SaveRoomMessages(room, cached);
    }

    private async Task<string> FanOutFilesAsync(IReadOnlyList<string> userIds, OutgoingBundle bundle, string? caption)
    {
        var failed = new List<string>();
        foreach (var id in userIds)
        {
            try
            {
                var room = await EnsureDirectRoomAsync(id);
                await SendBundleAsync(bundle, caption, room);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"여러 명 파일 실패 ({id}): {ex.Message}");
                failed.Add(LookupContactLoginId(id));
            }
        }

        return failed.Count == 0
            ? $"Sent to {userIds.Count}."
            : "Could not send to " + string.Join(", ", failed);
    }

    private async Task<string> FanOutSnapshotAsync(IReadOnlyList<string> userIds, string path)
    {
        var failed = new List<string>();
        foreach (var id in userIds)
        {
            try
            {
                var room = await EnsureDirectRoomAsync(id);
                await SendSnapshotFileAsync(path, room);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"여러 명 스냅샷 실패 ({id}): {ex.Message}");
                failed.Add(LookupContactLoginId(id));
            }
        }

        return failed.Count == 0
            ? $"Sent to {userIds.Count}."
            : "Could not send to " + string.Join(", ", failed);
    }

    private void OnContactSearchChanged(object sender, TextChangedEventArgs e)
    {
        ContactSearchPlaceholder.Visibility = ContactSearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _contactFilterRefreshing = true;
        try
        {
            CollectionViewSource.GetDefaultView(_contacts).Refresh();
            if (_selected != null && MatchesContactSearch(_selected))
                ContactList.SelectedItem = _selected;
        }
        finally
        {
            _contactFilterRefreshing = false;
        }
    }

    private void OnToggleTheme(object sender, RoutedEventArgs e) => ThemeService.Toggle();

    private void OnThemeChanged()
    {
        UpdateThemeGlyph();
        RenderMessages();
    }

    private void UpdateThemeGlyph() =>
        ThemeToggleButton.Content = ThemeService.IsDark ? "\uE706" : "\uE708";

    private void UpdateComposePlaceholder() =>
        ComposePlaceholder.Visibility = ComposeInputHelper.IsEmpty(ComposeBox) ? Visibility.Visible : Visibility.Collapsed;

    private void OnChatMenuClick(object sender, RoutedEventArgs e)
    {
        if (_currentRoomId == null)
            return;
        var menu = new ContextMenu
        {
            PlacementTarget = ChatMenuButton,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };
        var copyAll = new MenuItem { Header = "Copy entire chat", IsEnabled = _messages.Count > 0 };
        copyAll.Click += (_, _) => CopyMessagesToClipboard(_messages);
        menu.Items.Add(copyAll);
        var select = new MenuItem { Header = "Select messages", IsEnabled = _messages.Count > 0 };
        select.Click += (_, _) =>
        {
            _messageSelectionMode = true;
            UpdateMessageSelectionChrome();
        };
        menu.Items.Add(select);
        menu.Items.Add(new Separator());
        var clear = new MenuItem { Header = "Clear chat" };
        clear.SetResourceReference(StyleProperty, "DangerMenuItemStyle");
        clear.Click += (_, _) => OnClearChat(clear, new RoutedEventArgs());
        menu.Items.Add(clear);
        if (_selected?.CanDeleteGroup == true)
        {
            var deleteGroup = new MenuItem { Header = "Delete group" };
            deleteGroup.SetResourceReference(StyleProperty, "DangerMenuItemStyle");
            deleteGroup.Click += async (_, _) => await DeleteCurrentGroupAsync();
            menu.Items.Add(deleteGroup);
        }
        menu.IsOpen = true;
    }

    private void UpdateTaskbarBadge()
    {
        var total = _contacts.ToArray().Sum(c => c.UnreadCount);
        TaskbarBadgeHelper.SetUnreadCount(this, total);
        UpdateTrayAttention();
    }

    private void UpdateTrayAttention()
    {
        var total = _contacts.ToArray().Sum(c => c.UnreadCount);
        var tuckedAway = !IsVisible || WindowState == WindowState.Minimized;
        TrayApplicationService.Instance.SetUnreadAttention(tuckedAway && total > 0);
    }

    private void ZeroUnreadBadgeForPeer(string peerUserId)
    {
        var normalized = ChatIds.NormalizeUserId(peerUserId);
        var contact = _contacts.FirstOrDefault(c => ChatIds.NormalizeUserId(c.Id) == normalized);
        if (contact == null || contact.UnreadCount == 0)
            return;
        contact.UnreadCount = 0;
        UpdateTaskbarBadge();
    }

    private bool IsChatRenderedFor(ContactVm vm) =>
        ChatHeader.Visibility == Visibility.Visible
        && SameContactId(_renderedContactId, vm.Id)
        && SameContactId(_currentPeerId, vm.Id)
        && !string.IsNullOrEmpty(_renderedRoomId)
        && !string.IsNullOrEmpty(_currentRoomId)
        && ChatIds.NormalizeRoomId(_renderedRoomId) == ChatIds.NormalizeRoomId(_currentRoomId);

    private void MarkChatRendered(string roomId)
    {
        _renderedRoomId = ChatIds.NormalizeRoomId(roomId);
        _renderedContactId = _currentPeerId;
    }

    private ContactVm? HitTestContact(ListBox list, MouseButtonEventArgs e)
    {
        var hit = list.InputHitTest(e.GetPosition(list)) as DependencyObject;
        while (hit != null && hit is not ListBoxItem)
            hit = GetParentObject(hit);
        return hit is ListBoxItem { DataContext: ContactVm vm } ? vm : null;
    }

    private void OnContactPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_contactFilterRefreshing) return;
        if (sender is not ListBox list) return;
        var vm = HitTestContact(list, e);
        if (vm == null)
            return;
        _ = OpenContactChatAsync(vm);
    }

    private async Task OpenContactChatAsync(ContactVm vm, bool forceReload = false)
    {
        if (_contactSwitchInProgress)
        {
            _pendingOpenContact = vm;
            _pendingForceReload = forceReload;
            return;
        }

        _contactSwitchInProgress = true;
        _pendingOpenContact = vm;
        _pendingForceReload = forceReload;
        try
        {
            while (_pendingOpenContact != null)
            {
                var current = _pendingOpenContact;
                var force = _pendingForceReload;
                _pendingOpenContact = null;
                _pendingForceReload = false;
                await OpenContactChatCoreAsync(current, force);
            }
        }
        finally
        {
            _contactSwitchInProgress = false;
        }
    }

    private async Task OpenContactChatCoreAsync(ContactVm vm, bool forceReload = false)
    {
        SelectContactSilently(vm);
        if (!forceReload && IsChatRenderedFor(vm))
            return;

        FlushPersistCurrentRoomMessages();
        var loadGeneration = ++_messageLoadGeneration;
        try
        {
            _currentPeerId = vm.Id;
            ChatTitle.Text = vm.LoginId;
            ChatTitleHost.Cursor = vm.IsGroup ? Cursors.Hand : Cursors.Arrow;
            ChatHeader.DataContext = vm;
            ChatHeader.Visibility = Visibility.Visible;
            ComposePanel.Visibility = Visibility.Visible;
            EmptyStatePanel.Visibility = Visibility.Collapsed;
            _forceScrollToEnd = true;
            ClearMessageSelection();
            ClearReply();
            _currentRoomId = string.IsNullOrEmpty(vm.DirectRoomId)
                ? null
                : ChatIds.NormalizeRoomId(vm.DirectRoomId);
            if (string.IsNullOrEmpty(_currentRoomId))
            {
                if (vm.IsGroup)
                    return;
                if (IsServerUnreachable())
                    throw new InvalidOperationException("Server connection failed");
                try
                {
                    _currentRoomId = ChatIds.NormalizeRoomId(await _api.CreateDirectRoomAsync(vm.Id));
                }
                catch (Exception ex) when (IsServerUnreachable())
                {
                    throw new InvalidOperationException("Server connection failed", ex);
                }

                if (loadGeneration != _messageLoadGeneration)
                    return;
                vm.DirectRoomId = _currentRoomId;
            }

            if (!string.IsNullOrEmpty(_currentRoomId))
                PaintCachedMessagesIfCurrent(_currentRoomId, loadGeneration);

            if (vm.IsGroup && !IsServerUnreachable())
                _ = CacheGroupMembersBackground(_currentRoomId!, loadGeneration);

            if (!string.IsNullOrEmpty(_currentRoomId))
                _ = SubscribeRoomInBackground(_currentRoomId, loadGeneration);

            _ = LoadMessagesAsync(loadGeneration);
            RestoreContactListSelection(vm);
        }
        catch (Exception ex)
        {
            if (loadGeneration == _messageLoadGeneration)
            {
                _renderedContactId = null;
                _renderedRoomId = null;
            }
            AppLog.Error("연락처 선택", ex);
            AppDialog.Show(
                UserErrorMessages.ForUi(ex, "open chat"),
                "TS3 Messenger",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private async void OnContactRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ListBox list) return;
        var vm = HitTestContact(list, e);
        if (vm == null) return;
        SelectContactSilently(vm);
        if (AppDialog.Show(
                "Clear this chat for everyone on all devices? Server records stay for admins.",
                "Clear chat",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        if (!IsChatRenderedFor(vm))
            await OpenContactChatAsync(vm);
        await ClearCurrentRoomHistoryAsync();
    }

    private int _serverLostHandled;

    private void OnServerLost()
    {
        if (Interlocked.Exchange(ref _serverLostHandled, 1) == 1)
            return;
        Dispatcher.BeginInvoke(() =>
        {
            Interlocked.Exchange(ref _serverOnline, 0);
            Interlocked.Exchange(ref _serverLostHandled, 0);
            _pendingServerRecovery = true;
            _showMainWhenRestored = IsVisible && WindowState != WindowState.Minimized;
            TrayApplicationService.Instance.SetTrayStatus("LAN only");
            ApplyLanPresenceToContacts();
            AppLog.Info("서버 연결 끊김 — 로그인 유지, LAN 대화");
            BackgroundSignInService.Instance.BeginServerRecovery(_showMainWhenRestored);
        });
    }

    private async void OnLogout(object sender, RoutedEventArgs e)
    {
        if (AppDialog.Show(
                "Log out now?",
                "TS3 Messenger",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        try
        {
            await _api.LogoutAsync();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"로그아웃 API 실패: {ex.Message}");
            SessionCookieStore.Clear();
        }
        await _ws.DisposeAsync();
        _api.Dispose();
        BackgroundSignInService.Instance.StopRecovery();
        SessionBootstrap.ShowLoginWindow();
        PrepareForRealClose();
        Close();
    }

    public void PrepareForRealClose() => _allowRealClose = true;

    private void OnWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_allowRealClose || TrayApplicationService.Instance.ExitRequested)
            return;
        if (_keepMessengerOpen)
        {
            e.Cancel = true;
            return;
        }
        e.Cancel = true;
        TrayApplicationService.Instance.TryHideWindowOnUserClose(this);
    }

    private async void OnClearChat(object sender, RoutedEventArgs e)
    {
        if (_currentRoomId == null) return;
        if (AppDialog.Show(
                "Clear this chat for everyone on all devices? Server records stay for admins.",
                "Clear chat",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        await ClearCurrentRoomHistoryAsync();
    }

    private async Task ClearCurrentRoomHistoryAsync()
    {
        if (string.IsNullOrEmpty(_currentRoomId)) return;
        try
        {
            var roomId = ChatIds.NormalizeRoomId(_currentRoomId);
            await _api.ClearClientHistoryAsync(roomId, _ws);
            _offline.ClearRoomMessages(roomId);
            await BroadcastLanClientSyncAsync(roomId, "history_clear");
            _messages.Clear();
            _hasMoreOlderMessages = false;
            _senderFilePaths.Clear();
            _recipientSavePaths.Clear();
            _senderTransferStarted.Clear();
            _selected?.SetPreview(null, null, false);
            SortContactsByRecency();
            RenderMessages();
        }
        catch (Exception ex)
        {
            AppDialog.Show(
                UserErrorMessages.ForUi(ex, "Clear chat"),
                "TS3 Messenger",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
        }
    }

    private async Task LoadMessagesAsync(int loadGeneration)
    {
        var roomId = _currentRoomId;
        if (roomId == null) return;
        var local = await Task.Run(() => _offline.LoadRoomMessages(roomId)).ConfigureAwait(true);
        if (loadGeneration != _messageLoadGeneration || !IsUiRoomActive(roomId))
            return;
        var rows = ChatLocalHistoryHelper.TakeLatestWindow(local);
        var arrivedDuringLoad = _messages
            .Where(m => ChatIds.NormalizeRoomId(m.RoomId ?? "") == ChatIds.NormalizeRoomId(roomId)
                        && !local.Any(saved => SameIncomingMessage(saved, m.Id, m.ClientMessageId)))
            .ToList();
        if (arrivedDuringLoad.Count > 0)
            rows = ChatLocalHistoryHelper.TakeLatestWindow(
                ChatLocalHistoryHelper.MergeAndSort(rows, arrivedDuringLoad));
        var cleaned = WithoutOrphanLocalFileCards(rows);
        var droppedOrphanFile = cleaned.Count != rows.Count;
        rows = cleaned;
        _hasMoreOlderMessages = local.Count > rows.Count;
        ClearMessageSelection();
        ResetMessages(rows);
        AppLog.Info($"메시지 로드 {roomId}: {rows.Count}건 (older={_hasMoreOlderMessages})");
        ScheduleRenderMessages();
        MarkChatRendered(roomId);
        if (droppedOrphanFile)
            PersistCurrentRoomMessages();
        _ = MarkCurrentRoomReadIfViewingAsync();
        ScheduleOpenRoomFileMerge(roomId, loadGeneration);
    }

    private async Task LoadOlderMessagesAsync()
    {
        if (_loadingOlderMessages || !_hasMoreOlderMessages || _currentRoomId == null || _messages.Count == 0)
            return;

        var roomId = _currentRoomId;
        var loadGeneration = _messageLoadGeneration;
        var snapshot = _messages.ToList();
        var oldest = snapshot.OrderBy(m => m.SentAt).ThenBy(m => m.Id, StringComparer.OrdinalIgnoreCase).First();
        _loadingOlderMessages = true;
        _scrollAnchorFromBottom = MessageScroll.ScrollableHeight - MessageScroll.VerticalOffset;
        _preserveScrollFromBottom = true;
        try
        {
            var olderPage = await Task.Run(() => OlderLocalPage(roomId, oldest)).ConfigureAwait(true);
            if (loadGeneration != _messageLoadGeneration || !IsUiRoomActive(roomId))
                return;
            if (olderPage.Count == 0)
            {
                _hasMoreOlderMessages = false;
                return;
            }

            var localCount = await Task.Run(() => _offline.LoadRoomMessages(roomId).Count).ConfigureAwait(true);
            _hasMoreOlderMessages = localCount > snapshot.Count + olderPage.Count;
            ClearMessageSelection();
            ResetMessages(ChatLocalHistoryHelper.MergeAndSort(olderPage, snapshot));
            ScheduleRenderMessages();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"이전 메시지 로드 실패: {ex.Message}");
        }
        finally
        {
            _loadingOlderMessages = false;
        }
    }

    private List<ChatMessage> OlderLocalPage(string roomId, ChatMessage oldest)
    {
        var older = _offline.LoadRoomMessages(roomId)
            .Where(m => IsBeforeMessage(m, oldest))
            .OrderBy(m => m.SentAt)
            .ThenBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (older.Count <= ChatLocalHistoryHelper.MessagePageSize)
            return older;
        return older.TakeLast(ChatLocalHistoryHelper.MessagePageSize).ToList();
    }

    private static bool IsBeforeMessage(ChatMessage message, ChatMessage oldest)
    {
        var byTime = message.SentAt.CompareTo(oldest.SentAt);
        if (byTime != 0)
            return byTime < 0;
        return string.Compare(message.Id, oldest.Id, StringComparison.OrdinalIgnoreCase) < 0;
    }

    private void ApplyRoomClears(IReadOnlyList<ChatRoomClearSync> clears)
    {
        foreach (var clear in clears)
        {
            if (string.IsNullOrWhiteSpace(clear.RoomId) || string.IsNullOrWhiteSpace(clear.ClearedAt))
                continue;
            if (!DateTime.TryParse(
                    clear.ClearedAt,
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.RoundtripKind,
                    out var clearedAt))
                continue;
            clearedAt = ChatTimestamps.NormalizeUtc(clearedAt);
            var roomId = ChatIds.NormalizeRoomId(clear.RoomId);
            _offline.PruneMessagesAtOrBefore(roomId, clearedAt);
            if (roomId != ChatIds.NormalizeRoomId(_currentRoomId ?? ""))
                continue;
            var removed = RemoveMessagesWhere(m => m.SentAt <= clearedAt);
            if (removed > 0)
                RenderMessages();
        }
    }

    private async Task ApplyClientSyncAsync()
    {
        if (IsServerUnreachable())
            return;
        try
        {
            var sync = await _api.ClientSyncAsync();
            if (sync == null)
                return;
            ApplyRoomClears(sync.RoomClears);
            _offline.ApplyClientSync([], sync.HiddenMessageIds, sync.HiddenTransferIds);
            if (_currentRoomId == null)
                return;
            var hiddenMsg = new HashSet<string>(sync.HiddenMessageIds, StringComparer.OrdinalIgnoreCase);
            var hiddenXfer = new HashSet<string>(sync.HiddenTransferIds, StringComparer.OrdinalIgnoreCase);
            var removed = RemoveMessagesWhere(m =>
                hiddenMsg.Contains(m.Id)
                || (m.IsFileTransfer && !string.IsNullOrEmpty(m.FileTransferId) && hiddenXfer.Contains(m.FileTransferId)));
            if (removed > 0)
                RenderMessages();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"클라이언트 동기화 실패: {ex.Message}");
        }
    }

    /// <summary>
    /// One fill of server text that this PC does not already have. The marker stops it from running again.
    /// </summary>
    private async Task ImportMissingServerHistoryOnceAsync()
    {
        if (_offline.IsHistoryImportDone() || IsServerUnreachable())
            return;
        if (Interlocked.Exchange(ref _historyImportStarted, 1) == 1)
            return;

        var finished = false;
        try
        {
            var roomIds = _contacts
                .Select(c => c.DirectRoomId)
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Select(id => ChatIds.NormalizeRoomId(id!))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var roomId in roomIds)
            {
                if (IsServerUnreachable())
                    return;
                await ImportMissingRoomHistoryAsync(roomId);
            }

            _offline.MarkHistoryImportDone();
            finished = true;
            AppLog.Info($"서버에만 있던 글 가져오기 완료: {roomIds.Count}개 방");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"서버에만 있던 글 가져오기 실패: {ex.Message}");
        }
        finally
        {
            if (!finished)
                Interlocked.Exchange(ref _historyImportStarted, 0);
        }
    }

    private async Task ImportMissingRoomHistoryAsync(string roomId)
    {
        var local = await Task.Run(() => _offline.LoadRoomMessages(roomId));
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var message in local)
        {
            if (!string.IsNullOrEmpty(message.Id))
                known.Add(message.Id);
            if (!string.IsNullOrEmpty(message.ClientMessageId))
                known.Add(message.ClientMessageId);
        }

        var imported = new List<ChatMessage>();
        string? beforeId = null;
        for (var pageIndex = 0; pageIndex < 500; pageIndex++)
        {
            var page = beforeId == null
                ? await _api.LoadMessagesAsync(roomId, _me.id, 100)
                : await _api.LoadMessagesBeforeAsync(roomId, _me.id, beforeId, 100);
            if (page.Count == 0)
                break;

            var oldest = page
                .OrderBy(m => m.SentAt)
                .ThenBy(m => m.Id, StringComparer.OrdinalIgnoreCase)
                .First();
            if (beforeId != null && string.Equals(beforeId, oldest.Id, StringComparison.OrdinalIgnoreCase))
                break;

            foreach (var message in page)
            {
                if (string.IsNullOrEmpty(message.Id))
                    continue;
                var idIsNew = known.Add(message.Id);
                var clientAlreadyStored = !string.IsNullOrEmpty(message.ClientMessageId)
                    && !string.Equals(message.ClientMessageId, message.Id, StringComparison.OrdinalIgnoreCase)
                    && !known.Add(message.ClientMessageId);
                if (!idIsNew || clientAlreadyStored)
                    continue;
                imported.Add(message);
            }

            if (page.Count < 100)
                break;
            beforeId = oldest.Id;
        }

        if (imported.Count == 0)
            return;

        var merged = ChatLocalHistoryHelper.MergeAndSort(local, imported);
        await Task.Run(() => _offline.SaveRoomMessages(roomId, merged));
        if (!IsUiRoomActive(roomId))
            return;

        var added = false;
        foreach (var message in imported)
        {
            if (_messages.Any(existing =>
                    string.Equals(existing.Id, message.Id, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrEmpty(message.ClientMessageId)
                        && (string.Equals(existing.Id, message.ClientMessageId, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(existing.ClientMessageId, message.ClientMessageId, StringComparison.OrdinalIgnoreCase)))))
                continue;
            _messages.Add(message);
            added = true;
        }

        if (!added)
            return;
        SortMessagesByTime();
        _hasMoreOlderMessages = merged.Count > _messages.Count;
        ScheduleRenderMessages();
        if (_stickToBottom)
            ScrollMessagesToEnd();
    }

    private async Task BroadcastLanClientSyncAsync(string roomId, string type, string? messageId = null, string? transferId = null)
    {
        if (_lan == null)
            return;
        var recipients = RecipientsForRoom(roomId);
        if (recipients.Count == 0)
            return;
        var env = new LanEnvelope
        {
            Type = type,
            RoomId = roomId,
            SenderUserId = _me.id,
            MessageId = messageId,
            TransferId = transferId,
        };
        try
        {
            await _lan.SendToUsersAsync(recipients, env);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"LAN 동기화 알림 실패: {ex.Message}");
        }
    }

    private void ScheduleOpenRoomFileMerge(string roomId, int loadGeneration)
    {
        _ = Dispatcher.InvokeAsync(async () =>
        {
            if (loadGeneration != _messageLoadGeneration || !IsUiRoomActive(roomId))
                return;
            if (IsServerUnreachable())
                return;
            try
            {
                await MergeRoomFileTransfersAsync(roomId);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"파일 전송 목록 불러오기 실패: {ex.Message}");
            }
            if (loadGeneration != _messageLoadGeneration || !IsUiRoomActive(roomId))
                return;
            ScheduleRenderMessages();
            PersistCurrentRoomMessages();
            await MarkCurrentRoomReadIfViewingAsync();
        }, DispatcherPriority.Background);
    }

    private async Task EnsureRoomSubscribedAsync(string roomId)
    {
        var norm = ChatIds.NormalizeRoomId(roomId);
        if (!_subscribedRooms.Add(norm))
            return;
        await _ws.SubscribeAsync(norm);
    }

    private async Task RecoverRoomTransfersAsync()
    {
        if (_currentRoomId == null)
            return;

        foreach (var m in _messages.Where(x => x.IsFileTransfer && x.FileTransferId != null).ToList())
        {
            if (m.IsMine && m.FileStatus is "accepted" or "in_progress")
                await TryResumeOutgoingTransferAsync(m.FileTransferId!, m.FileName);
            else if (!m.IsMine && m.IsSnapshot && m.FileStatus is "accepted" or "in_progress")
                await EnsureIncomingSnapshotReceivingAsync(m);
            else if (!m.IsMine && m.FileStatus is "accepted" or "in_progress")
                await EnsureIncomingBundleReceivingAsync(m.FileTransferId!, m.RoomId);
        }
    }

    private HashSet<string> ActiveTransferRoomIds()
    {
        var rooms = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in _messages)
        {
            if (!m.IsFileTransfer || m.FileStatus is not ("accepted" or "in_progress" or "paused"))
                continue;
            if (!string.IsNullOrEmpty(m.RoomId))
                rooms.Add(ChatIds.NormalizeRoomId(m.RoomId));
        }

        foreach (var (transferId, status) in _transferViewerStatus)
        {
            if (status is not ("accepted" or "in_progress" or "paused"))
                continue;
            if (_transferRoomIds.TryGetValue(transferId, out var room))
                rooms.Add(ChatIds.NormalizeRoomId(room));
        }

        return rooms;
    }

    private List<ContactItem> FilterContactsForTransferResume(IReadOnlyList<ContactItem> contacts)
    {
        var rooms = ActiveTransferRoomIds();
        if (rooms.Count == 0)
            return [];
        return contacts
            .Where(c => !string.IsNullOrWhiteSpace(c.DirectRoomId)
                        && rooms.Contains(ChatIds.NormalizeRoomId(c.DirectRoomId)))
            .ToList();
    }

    private void ScheduleBackgroundTransferResume(List<ContactItem> contacts, List<RoomItem>? rooms, bool force = false)
    {
        if (!force && DateTime.UtcNow - _lastBackgroundTransferResumeUtc < BackgroundTransferResumeCooldown)
            return;
        var direct = FilterContactsForTransferResume(contacts);
        var groupRooms = rooms?
            .Where(r => string.Equals(r.RoomType, "group", StringComparison.OrdinalIgnoreCase))
            .Where(r => ActiveTransferRoomIds().Contains(ChatIds.NormalizeRoomId(r.Id)))
            .Select(r => new ContactItem { Id = r.Id, DirectRoomId = r.Id })
            .ToList() ?? [];
        if (direct.Count == 0 && groupRooms.Count == 0)
            return;
        _lastBackgroundTransferResumeUtc = DateTime.UtcNow;
        var generation = ++_transferResumeGeneration;
        _ = Dispatcher.InvokeAsync(async () =>
        {
            if (generation != _transferResumeGeneration)
                return;
            if (direct.Count > 0)
                await RecoverBackgroundRoomTransfersAsync(direct, generation);
            if (generation != _transferResumeGeneration)
                return;
            if (groupRooms.Count > 0)
                await RecoverBackgroundRoomTransfersAsync(groupRooms, generation);
        }, DispatcherPriority.Background);
    }

    /// <summary>
    /// Continues transfers the user already accepted, and auto-receives snapshots.
    /// Regular pending files stay pending until the user saves them. Never blocks opening a chat.
    /// </summary>
    private async Task RecoverBackgroundRoomTransfersAsync(IEnumerable<ContactItem> contacts, int generation)
    {
        var normMe = ChatIds.NormalizeUserId(_me.id);
        foreach (var c in contacts)
        {
            if (generation != _transferResumeGeneration)
                return;
            await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
            if (string.IsNullOrWhiteSpace(c.DirectRoomId))
                continue;
            var roomId = ChatIds.NormalizeRoomId(c.DirectRoomId);
            if (IsServerUnreachable())
                continue;
            await EnsureRoomSubscribedAsync(roomId);
            List<JsonElement> transfers;
            try
            {
                transfers = await _api.LoadRoomFileTransfersAsync(roomId);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"백그라운드 파일 복구 목록 실패 ({roomId}): {ex.Message}");
                continue;
            }

            foreach (var raw in transfers)
            {
                if (generation != _transferResumeGeneration)
                    return;
                var t = TransferJson.Parse(raw, roomId);
                var isMine = t.SenderUserId == normMe;
                var row = TransferJson.RowForViewer(t, _me.id, isMine);
                RememberTransferMeta(t);
                var status = ViewerStatus(t, row);
                if (status is "expired" or "cancelled" or "completed" or "failed" or "rejected")
                    continue;
                if (SnapshotTransferHelper.IsSnapshotFileName(t.FileName))
                {
                    var localPath = ResolveStoredImagePath(t.Id, t.FileName, status);
                    status = FileTransferViewStatus.WithLocalFileOverride(status, localPath);
                    if (!isMine && status == "pending")
                        await AcceptIncomingFileTransferCoreAsync(roomId, t.Id, t.FileName, true);
                    else if (!isMine && status is "accepted" or "in_progress")
                        await EnsureIncomingSnapshotReceivingByIdAsync(roomId, t.Id, t.FileName);
                    else if (isMine && status is "accepted" or "in_progress")
                        await TryResumeOutgoingTransferAsync(t.Id, t.FileName);
                    continue;
                }

                if (status is not ("accepted" or "in_progress"))
                    continue;
                if (!isMine)
                    await EnsureIncomingBundleReceivingAsync(t.Id, roomId);
                else
                    await TryResumeOutgoingTransferAsync(t.Id, t.FileName);
            }
        }

        if (generation == _transferResumeGeneration
            && _messages.Any(m => m.IsFileTransfer && !m.IsMine && m.FileStatus is "accepted" or "in_progress"))
            RenderMessages();
    }

    private async Task EnsureIncomingBundleReceivingAsync(string transferId, string roomId)
    {
        if (_transferStore.GetReceiver(transferId) == null || _recipientReceiveCts.ContainsKey(transferId))
            return;
        var normRoom = ChatIds.NormalizeRoomId(roomId);
        _punchWatchRooms[transferId] = normRoom;
        await RequestFilePunchBothAsync(normRoom, transferId);
        SchedulePunchWatch(transferId, normRoom);
    }

    private void RememberTransferMeta(RoomFileTransfer t)
    {
        if (string.IsNullOrEmpty(t.Id))
            return;
        if (!string.IsNullOrEmpty(t.RoomId))
            _transferRoomIds[t.Id] = t.RoomId;
        _transferSizes[t.Id] = t.FileSizeBytes;
        _transferRecipients[t.Id] = t.Recipients.Select(r => r.UserId).ToList();
        var isMine = t.SenderUserId == ChatIds.NormalizeUserId(_me.id);
        _transferViewerStatus[t.Id] = ViewerStatus(t, TransferJson.RowForViewer(t, _me.id, isMine));
        _groupSend.SyncRecipients(
            t.Id,
            t.Recipients.Select(r => (r.UserId, r.Status)).ToList());
        foreach (var r in t.Recipients)
        {
            if (r.Status is "accepted" or "in_progress" or "paused")
                _groupSend.OnRecipientAccepted(t.Id, r.UserId);
        }
    }

    private static string ViewerStatus(RoomFileTransfer t, TransferRecipientRow? row) =>
        string.IsNullOrEmpty(row?.Status) ? t.Status : row.Status;

    private async Task MarkTransferDeliveredIfNeededAsync(string transferId, TransferRecipientRow? row)
    {
        if (row == null || row.Delivered || !_deliveredMarked.Add(transferId))
            return;
        try
        {
            await _api.MarkFileTransferDeliveredAsync(transferId);
        }
        catch (Exception ex)
        {
            _deliveredMarked.Remove(transferId);
            AppLog.Warn($"파일 수신 확인 실패 ({transferId}): {ex.Message}");
        }
    }

    private bool IsSenderOnline(ChatMessage m)
    {
        var sender = ChatIds.NormalizeUserId(m.SenderUserId);
        var contact = _contacts.FirstOrDefault(c => ChatIds.NormalizeUserId(c.Id) == sender);
        return contact?.Online ?? true;
    }

    private async Task EnsureIncomingSnapshotReceivingByIdAsync(string roomId, string transferId, string fileName)
    {
        var savePath = SnapshotPaths.ReceivedFilePath(transferId, fileName);
        _recipientSavePaths[transferId] = savePath;
        _punchWatchRooms[transferId] = ChatIds.NormalizeRoomId(roomId);
        await RequestFilePunchBothAsync(roomId, transferId);
        SchedulePunchWatch(transferId, roomId);
    }

    private async Task TryResumeOutgoingTransferAsync(string transferId, string? fileName = null)
    {
        var status = _messages.FirstOrDefault(m => m.FileTransferId == transferId)?.FileStatus
                     ?? _transferViewerStatus.GetValueOrDefault(transferId);
        if (status is "cancelled" or "failed" or "rejected")
            return;
        if (status is "completed" && !_groupSend.AnyPending(transferId))
            return;
        await StartSenderTransferAsync(transferId, fileName);
    }

    /// <summary>Local files for an outgoing transfer, or null when this PC is not the one that sent it.</summary>
    private (List<string> Paths, List<long> Sizes)? ResolveSenderBundle(string transferId, string? fileName)
    {
        TryClaimLocalSenderTransfer(transferId, fileName);
        var state = _transferStore.GetSender(transferId);
        if (state != null && state.LocalPaths.Count > 0 && state.LocalPaths.Count == state.Sizes.Count)
            return (state.LocalPaths, state.Sizes);
        var path = ResolveSenderFilePath(transferId, fileName);
        if (path == null)
            return null;
        return ([path], [new FileInfo(path).Length]);
    }

    private string? ResolveSenderFilePath(string transferId, string? fileName = null)
    {
        if (_senderFilePaths.TryGetValue(transferId, out var senderPath) && File.Exists(senderPath))
            return senderPath;
        var msg = _messages.FirstOrDefault(m => m.FileTransferId == transferId);
        if (msg != null && !string.IsNullOrEmpty(msg.LocalImagePath) && File.Exists(msg.LocalImagePath))
            return msg.LocalImagePath;
        if (_transferLocalPaths.TryGetValue(transferId, out var known) && File.Exists(known))
            return known;
        var snapshotName = msg?.FileName ?? fileName;
        if (!string.IsNullOrEmpty(snapshotName) && SnapshotTransferHelper.IsSnapshotFileName(snapshotName))
        {
            var persisted = SnapshotPaths.ReceivedFilePath(transferId, snapshotName);
            if (File.Exists(persisted))
                return persisted;
        }

        return SnapshotPaths.TryFindPersistedPath(transferId);
    }

    private async Task EnsureIncomingSnapshotReceivingAsync(ChatMessage m)
    {
        if (string.IsNullOrEmpty(m.FileTransferId) || _currentRoomId == null)
            return;
        var savePath = SnapshotPaths.ReceivedFilePath(m.FileTransferId, m.FileName);
        _recipientSavePaths[m.FileTransferId] = savePath;
        if (m.FileStatus == "pending")
        {
            await AcceptIncomingFileAsync(m, savePath);
            return;
        }

        var roomId = TransferRoomId(m.FileTransferId!) ?? _currentRoomId!;
        await RequestFilePunchBothAsync(roomId, m.FileTransferId);
        SchedulePunchWatch(m.FileTransferId, roomId);
    }

    private void SchedulePunchWatch(string transferId, string? roomId = null)
    {
        if (roomId != null)
            _punchWatchRooms[transferId] = ChatIds.NormalizeRoomId(roomId);
        var generation = _punchWatchGeneration.GetValueOrDefault(transferId) + 1;
        _punchWatchGeneration[transferId] = generation;
        _ = RunPunchWatchAsync(transferId, generation);
    }

    private async Task RunPunchWatchAsync(string transferId, int generation)
    {
        int[] delaysMs = [0, 2000, 5000, 10000, 20000, 30000];
        foreach (var delay in delaysMs)
        {
            if (delay > 0)
                await Task.Delay(delay);
            if (_punchWatchGeneration.GetValueOrDefault(transferId) != generation)
                return;
            if (!ShouldContinuePunchWatch(transferId))
                return;

            await Dispatcher.InvokeAsync(async () =>
            {
                if (_punchWatchGeneration.GetValueOrDefault(transferId) != generation)
                    return;
                if (!ShouldContinuePunchWatch(transferId))
                    return;
                var punchRoom = _punchWatchRooms.TryGetValue(transferId, out var r)
                    ? r
                    : _currentRoomId;
                if (string.IsNullOrEmpty(punchRoom))
                    return;
                await RequestFilePunchBothAsync(punchRoom, transferId);
            });
        }
    }

    private bool ShouldContinuePunchWatch(string transferId)
    {
        if (_transferLocalPaths.TryGetValue(transferId, out var known) && File.Exists(known))
            return false;
        if (_recipientSavePaths.TryGetValue(transferId, out var savePath)
            && File.Exists(savePath)
            && new FileInfo(savePath).Length == _transferSizes.GetValueOrDefault(transferId))
            return false;
        var m = _messages.FirstOrDefault(x => x.FileTransferId == transferId);
        if (_recipientReceiveCts.ContainsKey(transferId))
            return false;
        if (m != null)
        {
            if (m.IsMine)
                return false;
            if (m.FileStatus is "completed" or "failed" or "rejected" or "cancelled" or "paused")
                return false;
            if (m.FileStatus == "pending")
                return false;
            if (m.IsSnapshot && TryGetImagePath(m, out _))
                return false;
            return true;
        }

        return _recipientSavePaths.ContainsKey(transferId) || _transferStore.GetReceiver(transferId) != null;
    }

    private string? TransferRoomId(string transferId)
    {
        if (_transferRoomIds.TryGetValue(transferId, out var room))
            return room;
        var m = _messages.FirstOrDefault(x => x.FileTransferId == transferId);
        if (m != null && !string.IsNullOrEmpty(m.RoomId))
            return ChatIds.NormalizeRoomId(m.RoomId);
        return _currentRoomId;
    }

    private async Task AcceptIncomingFileTransferCoreAsync(string roomId, string transferId, string fileName, bool isSnapshot)
    {
        if (!isSnapshot)
            return;
        var normRoom = ChatIds.NormalizeRoomId(roomId);
        var savePath = SnapshotPaths.ReceivedFilePath(transferId, fileName);
        _recipientSavePaths[transferId] = savePath;
        _punchWatchRooms[transferId] = normRoom;
        try
        {
            await _api.TryRespondFileTransferAsync(transferId, true);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"파일 수락 API 실패, LAN으로 진행: {ex.Message}");
        }

        if (_pendingFilePunches.TryGetValue(transferId, out var pending))
        {
            _pendingFilePunches.Remove(transferId);
            await OnFilePunch(pending);
            return;
        }

        await RequestFilePunchBothAsync(normRoom, transferId);
        SchedulePunchWatch(transferId, normRoom);
    }

    private void NotifyIncomingFileTransfer(string senderUserId, string fileName, bool isSnapshot)
    {
        var preview = isSnapshot ? "📷 Snapshot" : $"📎 {fileName}";
        ShowIncomingMessageNotification(senderUserId, preview);
    }

    private string LookupContactLoginId(string userId)
    {
        var norm = ChatIds.NormalizeUserId(userId);
        return _contacts.FirstOrDefault(c => ChatIds.NormalizeUserId(c.Id) == norm)?.LoginId ?? norm;
    }

    private async Task MergeRoomFileTransfersAsync(string roomId)
    {
        try
        {
            var transfers = await _api.LoadRoomFileTransfersAsync(roomId);
            var normMe = ChatIds.NormalizeUserId(_me.id);
            foreach (var raw in transfers)
            {
                var t = TransferJson.Parse(raw, roomId);
                var isMine = t.SenderUserId == normMe;
                if (!isMine && IsChatRoomInView(roomId))
                    await MarkTransferDeliveredIfNeededAsync(t.Id, TransferJson.RowForViewer(t, _me.id, false));
                UpsertFileMessage(raw, fallbackRoomId: roomId, render: false);
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"파일 전송 목록 불러오기 실패: {ex.Message}");
        }
    }

    private string? ResolveStoredImagePath(string transferId, string fileName, string status)
    {
        if (!SnapshotTransferHelper.IsImageTransfer(
                fileName,
                null,
                SnapshotTransferHelper.IsSnapshotFileName(fileName)))
            return null;
        if (_transferLocalPaths.TryGetValue(transferId, out var known) && File.Exists(known))
            return known;
        if (status == "completed")
        {
            var single = _transferStore.GetReceiver(transferId)?.TargetPaths
                         ?? _transferStore.GetSender(transferId)?.LocalPaths;
            if (single is { Count: 1 } && File.Exists(single[0]))
                return single[0];
        }
        var received = SnapshotPaths.ReceivedFilePath(transferId, fileName);
        if (File.Exists(received))
            return received;
        var discovered = SnapshotPaths.TryFindPersistedPath(transferId);
        if (discovered != null)
            return discovered;
        if (status != "completed")
            return null;
        if (_senderFilePaths.TryGetValue(transferId, out var sent) && File.Exists(sent))
            return sent;
        return null;
    }

    private bool IsChatRoomInView(string roomId)
    {
        // Only an active (foreground) window counts as "seen"; a window left behind other
        // apps or sitting in the taskbar must not send read receipts.
        if (string.IsNullOrEmpty(roomId) || !IsVisible || !IsActive)
            return false;
        if (WindowState == WindowState.Minimized)
            return false;
        return IsUiRoomActive(roomId);
    }

    private static bool IsUiRoomActive(string? roomId, string? currentRoomId) =>
        ChatIds.NormalizeRoomId(roomId ?? "") == ChatIds.NormalizeRoomId(currentRoomId ?? "");

    private bool IsUiRoomActive(string? roomId) => IsUiRoomActive(roomId, _currentRoomId);

    private async Task MarkCurrentRoomReadIfViewingAsync()
    {
        if (_currentRoomId == null || !IsChatRoomInView(_currentRoomId))
            return;

        var roomId = _currentRoomId;
        var lastOther = _messages.LastOrDefault(m => !m.IsMine && !m.IsFileTransfer);
        if (lastOther != null)
        {
            try
            {
                var readId = ResolveServerMessageId(lastOther);
                await SendLanReadAsync(roomId, lastOther.ClientMessageId ?? lastOther.Id);
                if (!IsServerUnreachable() && IsServerMessageId(readId))
                {
                    await _ws.MarkReadAsync(roomId, readId);
                    await _api.MarkReadAsync(roomId, readId);
                }
            }
            catch (Exception ex)
            {
                AppLog.Warn($"읽음 표시 실패: {ex.Message}");
            }
        }

        if (!IsServerUnreachable())
            await MarkVisibleTransfersSeenAsync(roomId);
        if (_currentPeerId != null)
            ZeroUnreadBadgeForPeer(_currentPeerId);
    }

    /// <summary>Incoming files/snapshots count as seen (sender gets ✓✓) only once the window is in front.</summary>
    private async Task MarkVisibleTransfersSeenAsync(string roomId)
    {
        var unseen = _messages
            .Where(m => m.IsFileTransfer && !m.IsMine && !m.PeerDelivered && !string.IsNullOrEmpty(m.FileTransferId)
                        && IsUiRoomActive(m.RoomId, roomId))
            .ToList();
        foreach (var m in unseen)
        {
            if (!_deliveredMarked.Add(m.FileTransferId!))
                continue;
            try
            {
                await _api.MarkFileTransferDeliveredAsync(m.FileTransferId!);
                m.PeerDelivered = true;
            }
            catch (Exception ex)
            {
                _deliveredMarked.Remove(m.FileTransferId!);
                AppLog.Warn($"파일 확인 표시 실패 ({m.FileTransferId}): {ex.Message}");
            }
        }
    }

    private const double BubbleMaxWidth = 480;
    private static readonly TimeSpan MessageGroupWindow = TimeSpan.FromMinutes(5);
    private readonly Dictionary<string, TransferView> _transferViews = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (DateTime Stamp, System.Windows.Media.Imaging.BitmapSource Image)> _imageCache =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _imageDecodePending = new(StringComparer.OrdinalIgnoreCase);
    private bool _forceScrollToEnd = true;
    private bool _stickToBottom = true;
    private bool _adjustingScroll;
    private bool _scrollToEndQueued;
    private int _scrollToEndAttempts;

    /// <summary>Live parts of a rendered file card, so progress ticks update it without a full re-render.</summary>
    private sealed class TransferView
    {
        public required ChatMessage Message { get; init; }
        public required TextBlock Glyph { get; init; }
        public required TextBlock Status { get; init; }
        public required ProgressBar Progress { get; init; }
    }

    private ScrollViewer? _messageScroll;

    private ScrollViewer MessageScroll
    {
        get
        {
            if (_messageScroll != null)
                return _messageScroll;
            MessageList.ApplyTemplate();
            _messageScroll = MessageList.Template.FindName("PART_Scroll", MessageList) as ScrollViewer
                ?? throw new InvalidOperationException("Chat scroll viewer was not created.");
            return _messageScroll;
        }
    }

    private void SortMessagesByTime()
    {
        var ordered = _messages.OrderBy(m => m.SentAt).ThenBy(m => m.Id, StringComparer.OrdinalIgnoreCase).ToList();
        for (var i = 0; i < ordered.Count; i++)
        {
            var current = _messages.IndexOf(ordered[i]);
            if (current != i)
                _messages.Move(current, i);
        }
    }

    private void ResetMessages(IEnumerable<ChatMessage> rows)
    {
        _messages.Clear();
        foreach (var row in rows)
            _messages.Add(row);
    }

    private int RemoveMessagesWhere(Predicate<ChatMessage> match)
    {
        var removed = 0;
        for (var i = _messages.Count - 1; i >= 0; i--)
        {
            if (!match(_messages[i]))
                continue;
            _messages.RemoveAt(i);
            removed++;
        }

        return removed;
    }

    private void OnMessageScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_adjustingScroll)
            return;

        if (_preserveScrollFromBottom && e.ExtentHeightChange > 0)
        {
            _adjustingScroll = true;
            try
            {
                MessageScroll.ScrollToVerticalOffset(Math.Max(0, MessageScroll.ScrollableHeight - _scrollAnchorFromBottom));
            }
            finally
            {
                _adjustingScroll = false;
            }

            _preserveScrollFromBottom = false;
            return;
        }

        if (e.VerticalChange < -0.5)
            _stickToBottom = false;
        else if (_stickToBottom && (e.ExtentHeightChange != 0 || e.ViewportHeightChange != 0))
        {
            ScrollMessagesToEnd();
            return;
        }
        else if (e.VerticalChange > 0.5 && IsAtEstimatedEnd() && !IsLastMessageRealized())
            RevealFurtherMessages();

        if (e.ExtentHeightChange == 0 && e.ViewportHeightChange == 0)
            _stickToBottom = IsNearRealBottom();
        if (!_loadingOlderMessages && _hasMoreOlderMessages && MessageScroll.VerticalOffset < 80)
            _ = LoadOlderMessagesAsync();
    }

    private void OnMessagePreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta >= 0)
            return;
        Dispatcher.BeginInvoke(RevealIfStuckBeforeLastMessage, DispatcherPriority.Background);
    }

    private void RevealIfStuckBeforeLastMessage()
    {
        if (_adjustingScroll || _messages.Count == 0 || !IsAtEstimatedEnd() || IsLastMessageRealized())
            return;
        if (_stickToBottom)
            ScrollMessagesToEnd();
        else
            RevealFurtherMessages();
    }

    private bool IsAtEstimatedEnd() =>
        MessageScroll.ScrollableHeight - MessageScroll.VerticalOffset <= 40;

    private bool IsNearRealBottom() =>
        IsLastMessageRealized() && IsAtEstimatedEnd();

    private bool IsLastMessageRealized() =>
        _messages.Count == 0 || HighestRealizedIndex() >= _messages.Count - 1;

    private int HighestRealizedIndex()
    {
        var highest = -1;
        var generator = MessageList.ItemContainerGenerator;
        for (var i = 0; i < _messages.Count; i++)
        {
            if (generator.ContainerFromIndex(i) != null)
                highest = i;
        }

        return highest;
    }

    private void RevealFurtherMessages()
    {
        var highest = HighestRealizedIndex();
        if (highest < 0 || highest >= _messages.Count - 1)
            return;
        var target = Math.Min(_messages.Count - 1, highest + 8);
        _adjustingScroll = true;
        try
        {
            MessageList.ScrollIntoView(_messages[target]);
        }
        finally
        {
            _adjustingScroll = false;
        }
    }

    private void BindMessageRow(ListBoxItem container, ChatMessage message)
    {
        var index = _messages.IndexOf(message);
        if (index < 0)
            return;
        try
        {
            container.Content = BuildVirtualMessageItem(message, index);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"메시지 렌더 실패 ({message.Id}): {ex.Message}");
            container.Content = new TextBlock
            {
                Text = "(message could not be displayed)",
                Margin = new Thickness(12, 4, 12, 4),
                Opacity = 0.65,
                HorizontalAlignment = message.IsMine ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            };
        }
    }

    private void UnbindMessageRow(ChatMessage message)
    {
        if (string.IsNullOrEmpty(message.FileTransferId))
            return;
        if (_transferViews.TryGetValue(message.FileTransferId, out var view)
            && ReferenceEquals(view.Message, message))
            _transferViews.Remove(message.FileTransferId);
    }

    private UIElement BuildVirtualMessageItem(ChatMessage message, int index)
    {
        var panel = new StackPanel();
        var day = ChatTimestamps.ToCompanyLocal(message.SentAt).Date;
        var showDay = index == 0
            || ChatTimestamps.ToCompanyLocal(_messages[index - 1].SentAt).Date != day;
        if (showDay)
            panel.Children.Add(BuildDateChip(message.SentAt));

        var joinsPrevious = index > 0 && IsSameMessageGroup(_messages[index - 1], message);
        var joinsNext = index + 1 < _messages.Count && IsSameMessageGroup(message, _messages[index + 1]);
        panel.Children.Add(BuildMessageRow(message, joinsPrevious, joinsNext));
        return panel;
    }

    private void RefreshVisibleMessageRows()
    {
        if (!MessageList.IsLoaded)
            return;
        MessageList.UpdateLayout();
        for (var i = 0; i < _messages.Count; i++)
        {
            if (MessageList.ItemContainerGenerator.ContainerFromIndex(i) is ListBoxItem item)
                BindMessageRow(item, _messages[i]);
        }
    }

    private void RefreshNeighborRows(int index)
    {
        if (index > 0)
        {
            if (MessageList.ItemContainerGenerator.ContainerFromIndex(index - 1) is ListBoxItem previous)
                BindMessageRow(previous, _messages[index - 1]);
        }
    }

    private void RenderMessages()
    {
        try
        {
            RefreshVisibleMessageRows();
        }
        catch (Exception ex)
        {
            AppLog.Warn($"메시지 목록 렌더 실패: {ex.Message}");
        }

        UpdateMessageSelectionChrome();
        if (_forceScrollToEnd)
        {
            _forceScrollToEnd = false;
            _stickToBottom = true;
            Dispatcher.BeginInvoke(ScrollMessagesToEnd, DispatcherPriority.Loaded);
        }
    }

    private void ScrollMessagesToEnd()
    {
        if (_messages.Count == 0 || _scrollToEndQueued)
            return;
        _scrollToEndAttempts = 6;
        _scrollToEndQueued = true;
        BringTailIntoView();
    }

    private void BringTailIntoView()
    {
        _scrollToEndQueued = false;
        if (_messages.Count == 0 || !_stickToBottom || _adjustingScroll)
            return;
        _adjustingScroll = true;
        try
        {
            MessageList.ScrollIntoView(_messages[^1]);
            MessageScroll.ScrollToEnd();
        }
        finally
        {
            _adjustingScroll = false;
        }

        if (IsLastMessageRealized() || --_scrollToEndAttempts <= 0)
            return;
        _scrollToEndQueued = true;
        Dispatcher.BeginInvoke(BringTailIntoView, DispatcherPriority.Background);
    }

    private static bool IsSameMessageGroup(ChatMessage a, ChatMessage b) =>
        a.IsMine == b.IsMine
        && (b.SentAt - a.SentAt).Duration() <= MessageGroupWindow
        && ChatTimestamps.ToCompanyLocal(a.SentAt).Date == ChatTimestamps.ToCompanyLocal(b.SentAt).Date;

    private static UIElement BuildDateChip(DateTime sentAt)
    {
        var text = new TextBlock
        {
            Text = ChatTimestamps.FormatDayHeader(sentAt),
            FontSize = 12,
            FontWeight = FontWeights.Medium,
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "DateChipTextBrush");
        var chip = new Border
        {
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(11, 3, 11, 4),
            Margin = new Thickness(0, 12, 0, 8),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = text,
        };
        chip.SetResourceReference(Border.BackgroundProperty, "DateChipBrush");
        return chip;
    }

    private UIElement BuildMessageRow(ChatMessage m, bool joinsPrevious, bool joinsNext)
    {
        var isSelected = _selectedMessageIds.Contains(m.Id);
        var align = m.IsMine ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        var isSnapshotPreview = m.IsFileTransfer && m.IsSnapshot;
        var emojiOnly = !m.IsFileTransfer
                        && ChatEmojiHelper.IsEmojiOnlyMessage(ComposeInputHelper.NormalizeNewlines(m.PlainText ?? ""));

        // Grouped bubbles share a flat inner corner; the last one in a group gets the "tail" corner.
        const double round = 16, inner = 6, tail = 3;
        var top = joinsPrevious ? inner : round;
        var bottom = joinsNext ? inner : tail;
        var corners = m.IsMine
            ? new CornerRadius(round, top, bottom, round)
            : new CornerRadius(top, round, round, bottom);

        var bubble = new Border
        {
            CornerRadius = corners,
            Padding = emojiOnly ? new Thickness(2)
                : isSnapshotPreview ? new Thickness(4)
                : m.IsFileTransfer ? new Thickness(10, 10, 12, 7)
                : new Thickness(12, 7, 10, 7),
            MaxWidth = BubbleMaxWidth,
            HorizontalAlignment = align,
            Tag = m,
            Cursor = m.IsFileTransfer ? Cursors.Hand : Cursors.Arrow,
            BorderThickness = new Thickness(m.IsMine || emojiOnly ? 0 : 1),
        };
        if (emojiOnly)
            bubble.Background = Brushes.Transparent;
        else
            bubble.SetResourceReference(Border.BackgroundProperty, m.IsMine ? "BubbleMineBrush" : "BubbleTheirsBrush");
        bubble.SetResourceReference(Border.BorderBrushProperty, "BubbleTheirsBorderBrush");
        bubble.SetResourceReference(TextElement.ForegroundProperty,
            emojiOnly ? "TextPrimaryBrush" : m.IsMine ? "BubbleMineTextBrush" : "BubbleTheirsTextBrush");
        bubble.Child = m.IsFileTransfer
            ? isSnapshotPreview ? BuildImageBubbleContent(m) : BuildFileBubbleContent(m)
            : BuildTextBubbleContent(m, emojiOnly);

        bubble.PreviewMouseLeftButtonDown += OnBubblePreviewMouseDown;
        bubble.PreviewMouseMove += OnBubblePreviewMouseMove;
        bubble.PreviewMouseLeftButtonUp += OnBubblePreviewMouseUp;
        if (m.IsFileTransfer)
            bubble.MouseRightButtonUp += OnFileBubbleRightClick;
        else
            bubble.MouseRightButtonUp += OnMessageBubbleRightClick;

        var row = new Grid
        {
            Margin = new Thickness(0, joinsPrevious ? 1 : 5, 0, joinsNext ? 1 : 3),
        };
        if (isSelected)
            row.SetResourceReference(Panel.BackgroundProperty, "AccentSoftBrush");
        var bubbleHost = WrapBubbleWithSelectionChrome(bubble, isSelected, align);
        if (_selected?.IsGroup == true && !m.IsMine)
        {
            var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Left };
            stack.Children.Add(bubbleHost);
            var senderId = LookupContactLoginId(m.SenderUserId);
            if (!string.IsNullOrWhiteSpace(senderId))
            {
                var name = new TextBlock
                {
                    Text = senderId,
                    FontSize = 11.5,
                    Margin = new Thickness(4, 2, 0, 0),
                    HorizontalAlignment = HorizontalAlignment.Left,
                };
                name.SetResourceReference(TextBlock.ForegroundProperty, "TextMutedBrush");
                stack.Children.Add(name);
            }
            row.Children.Add(stack);
        }
        else
        {
            row.Children.Add(bubbleHost);
        }
        return row;
    }

    private static UIElement WrapBubbleWithSelectionChrome(Border bubble, bool isSelected, HorizontalAlignment align)
    {
        if (!isSelected)
            return bubble;
        var host = new Grid
        {
            HorizontalAlignment = align,
            MaxWidth = bubble.MaxWidth,
            Margin = new Thickness(0, 3, 0, 3),
        };
        host.Children.Add(bubble);
        var badge = new Border
        {
            Width = 22,
            Height = 22,
            CornerRadius = new CornerRadius(11),
            BorderThickness = new Thickness(2),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, -6, -6, 0),
            Child = new TextBlock
            {
                Text = "\uE73E",
                FontFamily = (FontFamily)Application.Current.FindResource("IconFont"),
                Foreground = Brushes.White,
                FontSize = 11,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        badge.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
        badge.SetResourceReference(Border.BorderBrushProperty, "SurfaceBrush");
        Panel.SetZIndex(badge, 2);
        host.Children.Add(badge);
        return host;
    }

    private static UIElement BuildTextBubbleContent(ChatMessage m, bool emojiOnly)
    {
        if (ChatHistoryClipboard.TrySplitReply(m.PlainText, out var quote, out var replyText))
            return BuildReplyBubbleContent(m, quote, replyText);

        if (emojiOnly)
        {
            var stack = new StackPanel
            {
                HorizontalAlignment = m.IsMine ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            };
            var emojiText = ChatMessageTextHelper.CreateMessageContent(m.PlainText, ownMessage: m.IsMine);
            emojiText.HorizontalAlignment = m.IsMine ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            stack.Children.Add(emojiText);
            var chip = new Border
            {
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(7, 1, 7, 2),
                HorizontalAlignment = HorizontalAlignment.Right,
                Child = BuildMeta(m, "DateChipTextBrush"),
            };
            chip.SetResourceReference(Border.BackgroundProperty, "DateChipBrush");
            stack.Children.Add(chip);
            return stack;
        }

        // Short one-line messages keep the time on the same row. Anything wider gets the time
        // on its own line, so it never paints over the text.
        var text = ChatMessageTextHelper.CreateMessageContent(m.PlainText, ownMessage: m.IsMine);
        var meta = BuildMeta(m);
        var singleLine = !ComposeInputHelper.NormalizeNewlines(m.PlainText ?? "").Contains('\n');
        var fitsInline = singleLine && (m.PlainText?.Length ?? 0) <= 42;

        if (fitsInline)
        {
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(text);
            Grid.SetColumn(meta, 1);
            meta.Margin = new Thickness(8, 6, 0, -1);
            meta.VerticalAlignment = VerticalAlignment.Bottom;
            row.Children.Add(meta);
            return row;
        }

        var body = new StackPanel();
        body.Children.Add(text);
        meta.HorizontalAlignment = HorizontalAlignment.Right;
        meta.Margin = new Thickness(16, 1, 0, -1);
        body.Children.Add(meta);
        return body;
    }

    /// <summary>Quoted message, a light rule, then the reply. The same body is what the other side receives.</summary>
    private static UIElement BuildReplyBubbleContent(ChatMessage m, string quote, string replyText)
    {
        var quoteBreak = quote.IndexOf('\n');
        var header = quoteBreak < 0 ? quote : quote[..quoteBreak];
        var quoted = quoteBreak < 0 ? "" : quote[(quoteBreak + 1)..];
        var metaBrush = m.IsMine ? "BubbleMineMetaBrush" : "BubbleTheirsMetaBrush";

        var stack = new StackPanel { MinWidth = 140 };
        var quoteHeader = new TextBlock
        {
            Text = header,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
        };
        quoteHeader.SetResourceReference(TextBlock.ForegroundProperty, metaBrush);
        stack.Children.Add(quoteHeader);

        if (quoted.Length > 0)
        {
            var quotedText = ChatMessageTextHelper.CreateMessageContent(quoted, ownMessage: m.IsMine);
            quotedText.Margin = new Thickness(0, 2, 0, 0);
            quotedText.SetResourceReference(TextElement.ForegroundProperty, metaBrush);
            stack.Children.Add(quotedText);
        }

        var rule = new Border
        {
            Height = 1,
            Margin = new Thickness(0, 8, 0, 8),
            Opacity = 0.85,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        rule.SetResourceReference(Border.BackgroundProperty, metaBrush);
        stack.Children.Add(rule);

        if (replyText.Length > 0)
            stack.Children.Add(ChatMessageTextHelper.CreateMessageContent(replyText, ownMessage: m.IsMine));

        var meta = BuildMeta(m);
        meta.HorizontalAlignment = HorizontalAlignment.Right;
        meta.Margin = new Thickness(16, 2, 0, -1);
        stack.Children.Add(meta);
        return stack;
    }

    private static TextBlock BuildMeta(ChatMessage m, string? brushKey = null)
    {
        var meta = new TextBlock
        {
            FontSize = 11,
            TextWrapping = TextWrapping.NoWrap,
            ToolTip = ChatTimestamps.Format(m.SentAt),
        };
        meta.SetResourceReference(TextBlock.ForegroundProperty,
            brushKey ?? (m.IsMine ? "BubbleMineMetaBrush" : "BubbleTheirsMetaBrush"));
        meta.Inlines.Add(new Run(ChatTimestamps.FormatShortTime(m.SentAt)));
        if (m.EditedAt != null)
            meta.Inlines.Add(new Run(" · edited") { FontSize = 10 });
        var ticks = MetaLabel(m);
        if (ticks.Length > 0)
        {
            var tick = new Run(" " + ticks);
            if (brushKey == null && ticks == "✓✓")
                tick.SetResourceReference(TextElement.ForegroundProperty, "ReadReceiptMineBrush");
            meta.Inlines.Add(tick);
        }

        return meta;
    }

    private UIElement BuildImageBubbleContent(ChatMessage m)
    {
        var stack = new StackPanel();
        var hasPath = TryGetImagePath(m, out var path);
        var bitmap = hasPath ? LoadCachedImage(path) : null;
        var hasCaption = !string.IsNullOrWhiteSpace(m.Caption);
        var completed = m.FileStatus == "completed";
        var metaOnImage = bitmap != null && completed && !hasCaption;

        if (bitmap != null)
        {
            var (w, h) = FitImage(bitmap.Width, bitmap.Height, 320, 280);
            var host = new Grid { HorizontalAlignment = HorizontalAlignment.Left };
            host.Children.Add(new Border
            {
                Width = w,
                Height = h,
                CornerRadius = new CornerRadius(12),
                Background = new ImageBrush(bitmap) { Stretch = Stretch.UniformToFill },
            });
            if (metaOnImage)
            {
                var meta = BuildMeta(m);
                meta.Foreground = Brushes.White;
                foreach (var inline in meta.Inlines)
                    inline.ClearValue(TextElement.ForegroundProperty);
                host.Children.Add(new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(0x80, 0, 0, 0)),
                    CornerRadius = new CornerRadius(9),
                    Padding = new Thickness(7, 1, 7, 2),
                    Margin = new Thickness(0, 0, 6, 6),
                    HorizontalAlignment = HorizontalAlignment.Right,
                    VerticalAlignment = VerticalAlignment.Bottom,
                    Child = meta,
                });
            }

            stack.Children.Add(host);
        }

        if (bitmap == null || !completed)
        {
            var card = BuildFileCard(m, m.IsSnapshot ? "Snapshot" : "Image", null);
            card.Margin = new Thickness(6, bitmap == null ? 6 : 8, 8, 0);
            stack.Children.Add(card);
        }

        if (bitmap == null && completed && !TryGetImagePath(m, out _))
        {
            var note = new TextBlock
            {
                Text = m.IsMine ? "Cannot show preview." : "File not found. Save again.",
                FontSize = 12,
                Margin = new Thickness(62, 2, 8, 0),
                TextWrapping = TextWrapping.Wrap,
            };
            note.SetResourceReference(TextBlock.ForegroundProperty, m.IsMine ? "BubbleMineMetaBrush" : "BubbleTheirsMetaBrush");
            stack.Children.Add(note);
        }

        AddCaption(stack, m, new Thickness(8, 6, 8, 0));
        if (!metaOnImage)
        {
            var meta = BuildMeta(m);
            meta.HorizontalAlignment = HorizontalAlignment.Right;
            meta.Margin = new Thickness(8, 2, 8, 3);
            stack.Children.Add(meta);
        }

        return stack;
    }

    private UIElement BuildFileBubbleContent(ChatMessage m)
    {
        var stack = new StackPanel { MinWidth = 220 };
        stack.Children.Add(BuildFileCard(m, FileTransferLabels.TitleText(m), FileTransferLabels.ItemsTooltip(m)));
        AddCaption(stack, m, new Thickness(0, 8, 0, 0));
        var meta = BuildMeta(m);
        meta.HorizontalAlignment = HorizontalAlignment.Right;
        meta.Margin = new Thickness(0, 3, -2, 0);
        stack.Children.Add(meta);
        return stack;
    }

    /// <summary>Icon circle (doubles as the click action hint), title, "size · status" and a thin progress bar.</summary>
    private FrameworkElement BuildFileCard(ChatMessage m, string title, string? tooltip)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var glyph = new TextBlock
        {
            Text = FileCardGlyph(m),
            FontFamily = (FontFamily)FindResource("IconFont"),
            FontSize = 18,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        glyph.SetResourceReference(TextBlock.ForegroundProperty, "OnAccentBrush");
        var icon = new Border
        {
            Width = 44,
            Height = 44,
            CornerRadius = new CornerRadius(22),
            VerticalAlignment = VerticalAlignment.Center,
            Child = glyph,
        };
        icon.SetResourceReference(Border.BackgroundProperty, m.IsMine ? "BubbleMineSoftBrush" : "AccentBrush");
        grid.Children.Add(icon);

        var info = new StackPanel { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        info.Children.Add(new TextBlock
        {
            Text = title,
            FontWeight = FontWeights.SemiBold,
            FontSize = 14,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 320,
            ToolTip = tooltip,
        });
        var status = new TextBlock
        {
            Text = FileCardStatusLine(m),
            FontSize = 12.5,
            Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        status.SetResourceReference(TextBlock.ForegroundProperty, m.IsMine ? "BubbleMineMetaBrush" : "BubbleTheirsMetaBrush");
        info.Children.Add(status);
        var progress = new ProgressBar
        {
            Value = FileTransferLabels.Percent(m),
            Margin = new Thickness(0, 6, 0, 2),
            Visibility = IsTransferActive(m) ? Visibility.Visible : Visibility.Collapsed,
        };
        progress.SetResourceReference(StyleProperty, "ThinProgressBarStyle");
        progress.SetResourceReference(BackgroundProperty, m.IsMine ? "BubbleMineSoftBrush" : "ProgressTrackBrush");
        progress.SetResourceReference(ForegroundProperty, m.IsMine ? "BubbleMineTextBrush" : "AccentBrush");
        info.Children.Add(progress);
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        if (!string.IsNullOrEmpty(m.FileTransferId))
        {
            _transferViews[m.FileTransferId] = new TransferView
            {
                Message = m,
                Glyph = glyph,
                Status = status,
                Progress = progress,
            };
        }

        return grid;
    }

    private void UpdateTransferView(TransferView view)
    {
        var m = view.Message;
        view.Glyph.Text = FileCardGlyph(m);
        view.Status.Text = FileCardStatusLine(m);
        view.Progress.Value = FileTransferLabels.Percent(m);
        view.Progress.Visibility = IsTransferActive(m) ? Visibility.Visible : Visibility.Collapsed;
    }

    private static bool IsTransferActive(ChatMessage m) =>
        m.FileStatus is "accepted" or "in_progress" or "paused";

    private string FileCardStatusLine(ChatMessage m)
    {
        var size = FileSizeFormatter.Format(m.FileSizeBytes);
        var status = FileTransferLabels.Status(m, IsSenderOnline(m));
        return string.IsNullOrEmpty(status) ? size : $"{size} · {status}";
    }

    private static string FileCardGlyph(ChatMessage m) =>
        m.FileStatus switch
        {
            "pending" when !m.IsMine => "\uE896",
            "accepted" or "in_progress" => "\uE769",
            "paused" => "\uE768",
            "cancelled" or "rejected" or "expired" or "failed" => "\uE711",
            _ when m.IsImageTransfer => "\uEB9F",
            _ when m.IsFolder => "\uE8B7",
            _ => "\uE8A5",
        };

    private static void AddCaption(StackPanel stack, ChatMessage m, Thickness margin)
    {
        if (string.IsNullOrWhiteSpace(m.Caption))
            return;
        var caption = ChatMessageTextHelper.CreateMessageContent(m.Caption, ownMessage: m.IsMine);
        caption.Margin = margin;
        stack.Children.Add(caption);
    }

    private static (double W, double H) FitImage(double w, double h, double maxW, double maxH)
    {
        if (w <= 0 || h <= 0)
            return (maxW, maxH);
        var scale = Math.Min(1, Math.Min(maxW / w, maxH / h));
        return (Math.Max(80, w * scale), Math.Max(60, h * scale));
    }

    private System.Windows.Media.Imaging.BitmapSource? LoadCachedImage(string path)
    {
        DateTime stamp;
        long fileLength;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0 || info.Length > MaxBubblePreviewImageBytes)
                return null;
            if (!SnapshotTransferHelper.IsImageFileName(info.Name))
                return null;
            stamp = info.LastWriteTimeUtc;
            fileLength = info.Length;
        }
        catch
        {
            return null;
        }

        if (_imageCache.TryGetValue(path, out var hit) && hit.Stamp == stamp)
            return hit.Image;

        if (fileLength > MaxBubblePreviewDecodeBytes)
            return null;

        lock (_imageDecodePending)
        {
            if (!_imageDecodePending.Add(path))
                return null;
        }

        var capturedStamp = stamp;
        _ = Task.Run(() =>
        {
            try
            {
                var image = ScreenCaptureService.TryLoadPreviewImage(path);
                if (image != null)
                    _imageCache[path] = (capturedStamp, image);
            }
            finally
            {
                lock (_imageDecodePending)
                    _imageDecodePending.Remove(path);
            }

            Dispatcher.BeginInvoke(ScheduleRenderMessages);
        });

        return null;
    }

    private void PaintCachedMessagesIfCurrent(string roomId, int loadGeneration)
    {
        if (loadGeneration != _messageLoadGeneration || !IsUiRoomActive(roomId))
            return;
        var cached = _offline.LoadRoomMessages(roomId);
        if (cached.Count == 0)
            return;
        var window = ChatLocalHistoryHelper.TakeLatestWindow(cached);
        ClearMessageSelection();
        ResetMessages(window);
        _hasMoreOlderMessages = cached.Count > window.Count;
        ScheduleRenderMessages();
        MarkChatRendered(roomId);
    }

    private async Task CacheGroupMembersBackground(string roomId, int loadGeneration)
    {
        if (loadGeneration != _messageLoadGeneration)
            return;
        try
        {
            var members = await _api.RoomMembersAsync(roomId).ConfigureAwait(false);
            _offline.SaveMembers(roomId, members);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"그룹 멤버 캐시 갱신 실패: {ex.Message}");
        }
    }

    private async Task SubscribeRoomInBackground(string roomId, int loadGeneration)
    {
        if (loadGeneration != _messageLoadGeneration)
            return;
        try
        {
            await EnsureRoomSubscribedAsync(roomId).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"방 구독 실패: {ex.Message}");
        }
    }

    private static string MetaLabel(ChatMessage m)
    {
        if (!m.IsMine)
            return "";
        return m.IsFileTransfer ? FileDeliveryLabel(m) : DeliveryLabel(m);
    }

    // Snapshots are received automatically, so only an explicit "seen" counts for them;
    // a file the peer accepted was necessarily looked at.
    private static string FileDeliveryLabel(ChatMessage m) =>
        m.PeerDelivered
        || (!m.IsSnapshot && m.FileStatus is "completed" or "accepted" or "in_progress" or "paused")
            ? "✓✓"
            : "✓";

    private void OnBubblePreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border { Tag: ChatMessage m })
            return;
        if (Keyboard.Modifiers is ModifierKeys.Control or ModifierKeys.Shift)
        {
            if (m.IsFileTransfer)
                return;
            e.Handled = true;
            if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && _selectionAnchorMessageId != null)
                SelectMessageRange(_selectionAnchorMessageId, m.Id);
            else
                ToggleMessageSelection(m.Id);
            _messageSelectionMode = _selectedMessageIds.Count > 0;
            RenderMessages();
            return;
        }

        _longPressMessage = m;
        _longPressActivated = false;
        _longPressStart = e.GetPosition(this);
        _longPressTimer?.Stop();
        _longPressTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(520) };
        _longPressTimer.Tick += OnLongPressTimerTick;
        _longPressTimer.Start();
    }

    private void OnBubblePreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_longPressTimer is not { IsEnabled: true } || _longPressMessage == null)
            return;
        var pos = e.GetPosition(this);
        var dx = pos.X - _longPressStart.X;
        var dy = pos.Y - _longPressStart.Y;
        if (dx * dx + dy * dy <= 36)
            return;
        _longPressTimer.Stop();
        _longPressMessage = null;
    }

    private void OnLongPressTimerTick(object? sender, EventArgs e)
    {
        _longPressTimer?.Stop();
        if (_longPressMessage == null)
            return;
        _longPressActivated = true;
        _messageSelectionMode = true;
        if (!_selectedMessageIds.Contains(_longPressMessage.Id))
            ToggleMessageSelection(_longPressMessage.Id);
        UpdateMessageSelectionChrome();
        RenderMessages();
    }

    private async void OnBubblePreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        _longPressTimer?.Stop();
        if (sender is not Border { Tag: ChatMessage m })
            return;

        if (_longPressActivated)
        {
            _longPressActivated = false;
            _longPressMessage = null;
            e.Handled = true;
            return;
        }

        _longPressMessage = null;

        if (_messageSelectionMode)
        {
            e.Handled = true;
            ToggleMessageSelection(m.Id);
            if (_selectedMessageIds.Count == 0)
                _messageSelectionMode = false;
            RenderMessages();
            return;
        }

        if (m.IsFileTransfer)
        {
            e.Handled = true;
            await HandleFileBubbleClickAsync(m);
        }
    }

    private async Task HandleFileBubbleClickAsync(ChatMessage m)
    {
        if (m.IsSnapshot && m.FileStatus == "completed" && TryGetImagePath(m, out var snapshotPath))
        {
            new ImagePreviewWindow(snapshotPath, this).ShowDialog();
            return;
        }

        if (m.IsImageTransfer && !m.IsSnapshot && m.FileStatus == "completed"
            && TryGetImagePath(m, out var imagePath) && IsOpenableImageFile(imagePath))
        {
            OpenImageFile(imagePath);
            return;
        }

        if (string.IsNullOrEmpty(m.FileTransferId))
            return;
        switch (m.FileStatus)
        {
            case "completed":
                ShowTransferInExplorer(m);
                break;
            case "pending" when !m.IsMine:
                await SaveIncomingTransferAsync(m);
                break;
            case "accepted" or "in_progress":
                await PauseFileTransferAsync(m);
                break;
            case "paused":
                await ResumeFileTransferAsync(m);
                break;
        }
    }

    /// <summary>
    /// What to highlight in Explorer: the saved folder for a folder bundle (it may have been
    /// renamed "name (1)"), otherwise the first file that still exists.
    /// </summary>
    private string? ResolveTransferLocation(ChatMessage m)
    {
        var id = m.FileTransferId!;
        var paths = m.IsMine
            ? _transferStore.GetSender(id)?.LocalPaths
            : _transferStore.GetReceiver(id)?.TargetPaths;
        if ((paths == null || paths.Count == 0) && _transferLocalPaths.TryGetValue(id, out var single))
            paths = [single];
        if (paths == null || paths.Count == 0)
            return null;

        if (m.IsFolder && m.Items.Count > 0)
        {
            var depth = m.Items[0].Path.Replace('\\', '/').Split('/').Length - 1;
            var top = paths[0];
            for (var i = 0; i < depth; i++)
                top = Path.GetDirectoryName(top) ?? top;
            if (Directory.Exists(top))
                return top;
        }

        return paths.FirstOrDefault(File.Exists);
    }

    private static bool IsOpenableImageFile(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists
                && info.Length > 0
                && info.Length <= MaxOpenImageBytes
                && SnapshotTransferHelper.IsImageFileName(info.Name);
        }
        catch
        {
            return false;
        }
    }

    private void OpenImageFile(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            AppLog.Warn($"이미지 열기 실패: {ex.Message}");
        }
    }

    private void ShowTransferInExplorer(ChatMessage m)
    {
        var target = ResolveTransferLocation(m);
        if (target == null)
        {
            AppDialog.Show("File not found. It may have been moved or deleted.", "TS3 Messenger",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"/select,\"{target}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            AppLog.Warn($"탐색기 열기 실패: {ex.Message}");
        }
    }

    private async Task SaveIncomingTransferAsync(ChatMessage m)
    {
        if (m.IsMine || m.FileStatus != "pending" || string.IsNullOrEmpty(m.FileTransferId))
            return;
        if (m.IsSnapshot)
        {
            await AcceptIncomingFileAsync(m, SnapshotPaths.ReceivedFilePath(m.FileTransferId, m.FileName));
            return;
        }

        var dlg = new OpenFolderDialog { Title = "Choose a folder to save to" };
        if (dlg.ShowDialog(this) != true || string.IsNullOrEmpty(dlg.FolderName))
            return;
        List<string> targets;
        try
        {
            targets = TransferTargetPlanner.Plan(dlg.FolderName, m.Items);
        }
        catch (Exception ex)
        {
            AppDialog.Show(UserErrorMessages.ForUi(ex, "save"), "TS3 Messenger",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        _transferStore.SetReceiver(new ReceiverTransferState
        {
            TransferId = m.FileTransferId,
            TargetPaths = targets,
            Sizes = m.Items.Select(i => i.Size).ToList(),
        });
        await AcceptIncomingFileAsync(m, dlg.FolderName);
    }

    private async Task PauseFileTransferAsync(ChatMessage m)
    {
        var transferId = m.FileTransferId!;
        var bytesDone = m.BytesDone;
        var receiver = _transferStore.GetReceiver(transferId);
        if (!m.IsMine && receiver != null)
            bytesDone = FileTransferTcpService.BytesOnDisk(receiver.TargetPaths, receiver.Sizes);
        m.FileStatus = "paused";
        AbortLocalFileTransfer(transferId);
        RenderMessages();
        try
        {
            UpsertFileMessage(await _api.PauseFileTransferAsync(transferId, bytesDone));
        }
        catch (Exception ex)
        {
            AppLog.Warn($"파일 일시정지 실패 ({transferId}): {ex.Message}");
        }
    }

    private async Task ResumeFileTransferAsync(ChatMessage m)
    {
        var transferId = m.FileTransferId!;
        try
        {
            m.FileStatus = "accepted";
            RenderMessages();
            var updated = await _api.ResumeFileTransferAsync(transferId);
            UpsertFileMessage(updated);
            if (m.IsMine)
                await StartSenderTransferAsync(transferId, m.FileName);
            else if (m.IsSnapshot)
                await EnsureIncomingSnapshotReceivingAsync(m);
            else
                await EnsureIncomingBundleReceivingAsync(transferId, m.RoomId);
        }
        catch (Exception ex)
        {
            m.FileStatus = "paused";
            RenderMessages();
            AppLog.Warn($"파일 재개 실패 ({transferId}): {ex.Message}");
        }
    }

    private void OnMessageBubbleRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border { Tag: ChatMessage m } || m.IsFileTransfer) return;
        if (_currentRoomId == null) return;
        e.Handled = true;
        if (sender is FrameworkElement fe)
            ShowMessageContextMenu(m, fe);
    }

    private void OnMessageScrollContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (_currentRoomId == null || _messages.Count == 0)
        {
            e.Handled = true;
            return;
        }

        var menu = new ContextMenu();
        var copyAll = new MenuItem { Header = "Copy entire chat" };
        copyAll.Click += (_, _) => CopyMessagesToClipboard(_messages);
        menu.Items.Add(copyAll);
        if (_selectedMessageIds.Count > 0)
        {
            menu.Items.Add(new Separator());
            var copySel = new MenuItem { Header = $"Copy {_selectedMessageIds.Count} selected" };
            copySel.Click += (_, _) => CopyMessagesToClipboard(GetSelectedMessages(), bodyOnly: true);
            menu.Items.Add(copySel);
        }

        MessageScroll.ContextMenu = menu;
    }

    private void ShowMessageContextMenu(ChatMessage anchor, FrameworkElement placementTarget)
    {
        var targets = GetContextTargetMessages(anchor);
        var textTargets = targets.Where(m => !m.IsFileTransfer).ToList();
        var menu = new ContextMenu { PlacementTarget = placementTarget };
        var selectedText = ChatMessageTextHelper.FindSelectedText(placementTarget);
        if (!string.IsNullOrEmpty(selectedText))
        {
            var copySelection = new MenuItem { Header = "Copy selection" };
            var snippet = selectedText;
            copySelection.Click += (_, _) =>
            {
                try { Clipboard.SetText(snippet); }
                catch (Exception ex) { AppLog.Warn($"선택 복사 실패: {ex.Message}"); }
            };
            menu.Items.Add(copySelection);
        }

        if (textTargets.Count > 0)
        {
            var copy = new MenuItem
            {
                Header = textTargets.Count > 1 ? $"Copy {textTargets.Count} messages" : "Copy",
            };
            copy.Click += (_, _) => CopyMessagesToClipboard(textTargets, bodyOnly: true);
            menu.Items.Add(copy);

            var reply = new MenuItem { Header = "Reply" };
            reply.Click += (_, _) => BeginReply(anchor);
            menu.Items.Add(reply);

            if (textTargets.Count == 1 && CanEditMessage(textTargets[0]))
            {
                var edit = new MenuItem { Header = "Edit" };
                edit.Click += (_, _) => BeginEdit(textTargets[0]);
                menu.Items.Add(edit);
            }

            var delete = new MenuItem
            {
                Header = textTargets.Count > 1 ? $"Delete {textTargets.Count} messages" : "Delete",
            };
            delete.SetResourceReference(StyleProperty, "DangerMenuItemStyle");
            delete.Click += async (_, _) => await DeleteMessagesAsync(textTargets);
            menu.Items.Add(delete);
        }

        menu.Items.Add(new Separator());
        var select = new MenuItem { Header = "Select" };
        select.Click += (_, _) => EnterSelectionMode(anchor);
        menu.Items.Add(select);

        if (menu.Items.Count == 0)
            return;

        placementTarget.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private List<ChatMessage> GetContextTargetMessages(ChatMessage anchor)
    {
        if (_selectedMessageIds.Contains(anchor.Id) && _selectedMessageIds.Count > 0)
            return GetSelectedMessages();
        return new List<ChatMessage> { anchor };
    }

    private List<ChatMessage> GetSelectedMessages() =>
        _messages.Where(m => _selectedMessageIds.Contains(m.Id)).OrderBy(m => m.SentAt).ToList();

    private void ToggleMessageSelection(string messageId)
    {
        if (!_selectedMessageIds.Add(messageId))
            _selectedMessageIds.Remove(messageId);
        _selectionAnchorMessageId = messageId;
    }

    private void EnterSelectionMode(ChatMessage anchor)
    {
        _messageSelectionMode = true;
        if (!_selectedMessageIds.Contains(anchor.Id))
            ToggleMessageSelection(anchor.Id);
        UpdateMessageSelectionChrome();
        RenderMessages();
    }

    private void SelectMessageRange(string fromId, string toId)
    {
        var ordered = _messages.OrderBy(m => m.SentAt).ToList();
        var fromIdx = ordered.FindIndex(m => m.Id == fromId);
        var toIdx = ordered.FindIndex(m => m.Id == toId);
        if (fromIdx < 0 || toIdx < 0) return;
        var start = Math.Min(fromIdx, toIdx);
        var end = Math.Max(fromIdx, toIdx);
        for (var i = start; i <= end; i++)
            _selectedMessageIds.Add(ordered[i].Id);
        _selectionAnchorMessageId = toId;
    }

    private void UpdateMessageSelectionChrome()
    {
        var count = _selectedMessageIds.Count;
        if (count == 0 && !_messageSelectionMode)
        {
            MessageSelectionPanel.Visibility = Visibility.Collapsed;
            ChatMenuButton.Visibility = Visibility.Visible;
            return;
        }

        MessageSelectionPanel.Visibility = Visibility.Visible;
        ChatMenuButton.Visibility = Visibility.Collapsed;
        MessageSelectionLabel.Text = count == 0 ? "Select messages" : $"{count} selected";
    }

    private void OnClearMessageSelection(object sender, RoutedEventArgs e) => ClearMessageSelection();

    private void ClearMessageSelection()
    {
        _selectedMessageIds.Clear();
        _selectionAnchorMessageId = null;
        _messageSelectionMode = false;
        _longPressActivated = false;
        _longPressMessage = null;
        _longPressTimer?.Stop();
        UpdateMessageSelectionChrome();
        RefreshVisibleMessageRows();
    }

    private void OnSelectAllMessages(object sender, RoutedEventArgs e)
    {
        _messageSelectionMode = true;
        foreach (var m in _messages)
            _selectedMessageIds.Add(m.Id);
        if (_messages.Count > 0)
            _selectionAnchorMessageId = _messages.OrderBy(m => m.SentAt).First().Id;
        UpdateMessageSelectionChrome();
        RenderMessages();
    }

    private void OnCopySelectedMessages(object sender, RoutedEventArgs e) =>
        CopyMessagesToClipboard(GetSelectedMessages(), bodyOnly: true);

    private async void OnDeleteSelectedMessages(object sender, RoutedEventArgs e)
    {
        var targets = GetSelectedMessages();
        if (targets.Count == 0) return;
        await DeleteMessagesAsync(targets);
        if (_selectedMessageIds.Count == 0)
            _messageSelectionMode = false;
        UpdateMessageSelectionChrome();
    }

    private void CopyMessagesToClipboard(IEnumerable<ChatMessage> messages, bool bodyOnly = false)
    {
        var list = messages.OrderBy(m => m.SentAt).ToList();
        if (list.Count == 0) return;
        var text = bodyOnly
            ? ChatHistoryClipboard.FormatBodies(list)
            : ChatHistoryClipboard.FormatMany(list, _me.login_id, PeerDisplayName());
        if (text.Length == 0)
            return;
        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"클립보드 Copy failed: {ex.Message}");
            AppDialog.Show("Could not copy to clipboard.", "TS3 Messenger",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private string PeerLoginId() => _selected?.LoginId ?? "peer";

    private string PeerDisplayName() => PeerLoginId();

    private async Task DeleteMessagesAsync(List<ChatMessage> targets)
    {
        if (_currentRoomId == null || targets.Count == 0) return;
        var prompt = targets.Count == 1
            ? "Delete this item for everyone on all devices?"
            : $"Delete these {targets.Count} items for everyone on all devices?";
        if (AppDialog.Show(
                prompt,
                "Delete messages",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        var failures = 0;
        foreach (var m in targets)
        {
            try
            {
                if (m.IsFileTransfer && !string.IsNullOrEmpty(m.FileTransferId))
                {
                    await _api.HideFileTransferClientAsync(_currentRoomId, m.FileTransferId);
                    _offline.RemoveFileTransfersFromAllRooms([m.FileTransferId]);
                    await BroadcastLanClientSyncAsync(_currentRoomId, "file_transfer_hidden", transferId: m.FileTransferId);
                }
                else
                {
                    await _api.HideMessageClientAsync(_currentRoomId, m.Id);
                    _offline.RemoveMessageFromRoom(_currentRoomId, m.Id);
                    await BroadcastLanClientSyncAsync(_currentRoomId, "message_hidden", messageId: m.Id);
                }
                RemoveMessagesWhere(x => x.Id == m.Id);
                _selectedMessageIds.Remove(m.Id);
            }
            catch (Exception ex)
            {
                failures++;
                AppLog.Warn($"Delete messages 실패 ({m.Id}): {ex.Message}");
            }
        }

        RenderMessages();
        if (_selectedMessageIds.Count == 0)
            _messageSelectionMode = false;
        UpdateMessageSelectionChrome();
        if (failures > 0)
        {
            AppDialog.Show($"{failures} message(s) could not be deleted.", "TS3 Messenger",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void BeginReply(ChatMessage message)
    {
        if (message.IsFileTransfer) return;
        ClearEdit();
        _replyTo = message;
        ReplyPreviewTitle.Text = "Reply";
        ReplyPreviewText.Text = ChatHistoryClipboard.FormatReplyQuote(message, _me.login_id, PeerLoginId());
        ReplyPreviewPanel.Visibility = Visibility.Visible;
        ComposeBox.Focus();
    }

    private void BeginEdit(ChatMessage message)
    {
        if (!CanEditMessage(message)) return;
        ClearReply();
        _editingMessage = message;
        ReplyPreviewTitle.Text = "Edit message";
        var preview = ComposeInputHelper.NormalizeNewlines(message.PlainText ?? "");
        ReplyPreviewText.Text = preview.Length > 120 ? preview[..117] + "..." : preview;
        ReplyPreviewPanel.Visibility = Visibility.Visible;
        ComposeInputHelper.SetPlainText(ComposeBox, message.PlainText ?? "");
        UpdateComposePlaceholder();
        ComposeBox.Focus();
    }

    private static bool CanEditMessage(ChatMessage message) =>
        !message.IsFileTransfer
        && message.IsMine
        && !ChatPlaintext.Display(message.Body).StartsWith("[", StringComparison.Ordinal)
        && !(message.Body ?? "").TrimStart().StartsWith("E1:", StringComparison.Ordinal);

    private void OnCancelReply(object sender, RoutedEventArgs e) => ClearComposeMode();

    private void ClearReply()
    {
        _replyTo = null;
        if (_editingMessage == null)
        {
            ReplyPreviewPanel.Visibility = Visibility.Collapsed;
            ReplyPreviewText.Text = "";
        }
    }

    private void ClearEdit()
    {
        _editingMessage = null;
        if (_replyTo == null)
        {
            ReplyPreviewPanel.Visibility = Visibility.Collapsed;
            ReplyPreviewText.Text = "";
        }
    }

    private void ClearComposeMode()
    {
        _replyTo = null;
        _editingMessage = null;
        ReplyPreviewPanel.Visibility = Visibility.Collapsed;
        ReplyPreviewText.Text = "";
    }

    private async Task AcceptIncomingFileAsync(ChatMessage m, string savePath)
    {
        if (string.IsNullOrEmpty(m.FileTransferId)) return;
        _recipientSavePaths[m.FileTransferId] = savePath;
        try
        {
            try
            {
                await _api.TryRespondFileTransferAsync(m.FileTransferId, true);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"파일 수락 API 실패, LAN으로 진행: {ex.Message}");
            }

            m.FileStatus = "accepted";
            RenderMessages();
            if (_pendingFilePunches.TryGetValue(m.FileTransferId, out var pending))
            {
                _pendingFilePunches.Remove(m.FileTransferId);
                await OnFilePunch(pending);
            }
            else
            {
                var room = TransferRoomId(m.FileTransferId) ?? _currentRoomId;
                if (room != null)
                {
                    await RequestFilePunchBothAsync(room, m.FileTransferId);
                    SchedulePunchWatch(m.FileTransferId, room);
                }
            }
        }
        catch (Exception ex)
        {
            AppDialog.Show(UserErrorMessages.ForUi(ex, "accept file"), "TS3 Messenger",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnFileBubbleRightClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not Border { Tag: ChatMessage m } || !m.IsFileTransfer) return;
        e.Handled = true;
        if (sender is FrameworkElement fe)
            ShowFileTransferContextMenu(m, fe);
    }

    private void ShowFileTransferContextMenu(ChatMessage m, FrameworkElement placementTarget)
    {
        var menu = new ContextMenu { PlacementTarget = placementTarget };
        var hasImage = TryGetImagePath(m, out var path);
        if (hasImage)
        {
            var copy = new MenuItem { Header = "Copy image" };
            copy.Click += (_, _) => CopyImageFileToClipboard(path);
            menu.Items.Add(copy);

            var save = new MenuItem { Header = "Save as" };
            save.Click += (_, _) => SaveImageFileAs(path, m);
            menu.Items.Add(save);

            var open = new MenuItem { Header = "View full size" };
            open.Click += (_, _) => new ImagePreviewWindow(path, this).ShowDialog();
            menu.Items.Add(open);
        }
        if (m.FileStatus == "completed" && !m.IsSnapshot)
        {
            var show = new MenuItem { Header = "Show in folder" };
            show.Click += (_, _) => ShowTransferInExplorer(m);
            menu.Items.Add(show);
        }

        if (!m.IsMine && m.FileStatus == "pending")
        {
            var save = new MenuItem { Header = "Save" };
            save.Click += async (_, _) => await SaveIncomingTransferAsync(m);
            menu.Items.Add(save);
        }

        if (CanCancelFileTransfer(m))
        {
            var cancel = new MenuItem { Header = "Cancel" };
            cancel.Click += async (_, _) => await CancelFileTransferAsync(m);
            menu.Items.Add(cancel);
        }

        if (menu.Items.Count > 0)
            menu.Items.Add(new Separator());
        var delete = new MenuItem { Header = "Delete" };
        delete.SetResourceReference(StyleProperty, "DangerMenuItemStyle");
        delete.Click += async (_, _) => await DeleteFileTransferAsync(m);
        menu.Items.Add(delete);
        placementTarget.ContextMenu = menu;
        menu.IsOpen = true;
    }

    private static bool CanCancelFileTransfer(ChatMessage m) =>
        m.IsFileTransfer
        && !string.IsNullOrEmpty(m.FileTransferId)
        && m.FileStatus is "pending" or "accepted" or "in_progress" or "paused";

    private async Task CancelFileTransferAsync(ChatMessage m)
    {
        if (!CanCancelFileTransfer(m))
            return;
        if (AppDialog.Show(
                "Cancel this file transfer?",
                "Cancel transfer",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;
        if (!await StopTransferOnServerAsync(m))
        {
            AppDialog.Show("Could not cancel the transfer on the server.", "TS3 Messenger",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        m.FileStatus = "cancelled";
        RenderMessages();
    }

    private async Task DeleteFileTransferAsync(ChatMessage m)
    {
        if (_currentRoomId == null || string.IsNullOrEmpty(m.FileTransferId))
            return;
        var active = CanCancelFileTransfer(m);
        var question = active
            ? "The transfer will be stopped. Do you want to continue?"
            : "Delete this item from the chat history for both sides?";
        if (AppDialog.Show(question, "Delete", MessageBoxButton.YesNo, MessageBoxImage.Question)
            != MessageBoxResult.Yes)
            return;

        var transferId = m.FileTransferId!;
        if (active && !await StopTransferOnServerAsync(m))
        {
            AppDialog.Show("Could not cancel the transfer on the server.", "TS3 Messenger",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            await _api.HideFileTransferClientAsync(ChatIds.NormalizeRoomId(_currentRoomId), transferId);
            _offline.RemoveFileTransfersFromAllRooms([transferId]);
            await BroadcastLanClientSyncAsync(_currentRoomId, "file_transfer_hidden", transferId: transferId);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"파일 전송 이력 숨김 실패 ({transferId}): {ex.Message}");
            AppDialog.Show("Could not remove the transfer from history.", "TS3 Messenger",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        RemoveMessagesWhere(x => x.FileTransferId == transferId);
        _selectedMessageIds.Remove($"file:{transferId}");
        CleanupSenderTransfer(transferId);
        _recipientSavePaths.Remove(transferId);
        _transferStore.Remove(transferId);
        RenderMessages();
    }

    /// <summary>Stops local sockets, cancels on the server, and removes half-written files.</summary>
    private async Task<bool> StopTransferOnServerAsync(ChatMessage m)
    {
        var transferId = m.FileTransferId!;
        _userCancelledTransfers.Add(transferId);
        AbortLocalFileTransfer(transferId);
        try
        {
            await _api.CancelFileTransferAsync(transferId);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"파일 Cancel transfer API 실패 ({transferId}): {ex.Message}");
            return false;
        }

        if (!m.IsMine)
            DeletePartialReceivedFiles(transferId);
        return true;
    }

    private void DeletePartialReceivedFiles(string transferId)
    {
        var state = _transferStore.GetReceiver(transferId);
        if (state == null)
            return;
        for (var i = 0; i < state.TargetPaths.Count && i < state.Sizes.Count; i++)
        {
            try
            {
                var info = new FileInfo(state.TargetPaths[i]);
                if (info.Exists && info.Length < state.Sizes[i])
                    info.Delete();
            }
            catch (Exception ex)
            {
                AppLog.Warn($"부분 수신 파일 삭제 실패: {ex.Message}");
            }
        }
    }

    private void AbortLocalFileTransfer(string transferId)
    {
        if (_senderTransferCts.Remove(transferId, out var sendCts))
        {
            try
            {
                sendCts.Cancel();
            }
            catch
            {
                // ignore
            }

            sendCts.Dispose();
        }

        if (_recipientReceiveCts.Remove(transferId, out var recvCts))
        {
            try
            {
                recvCts.Cancel();
            }
            catch
            {
                // ignore
            }

            recvCts.Dispose();
        }

        _senderTransferStarted.Remove(transferId);
    }

    private bool TryGetImagePath(ChatMessage m, out string path)
    {
        path = m.LocalImagePath ?? "";
        if (!string.IsNullOrEmpty(path) && File.Exists(path))
            return true;
        if (!string.IsNullOrEmpty(m.FileTransferId)
            && _transferLocalPaths.TryGetValue(m.FileTransferId, out var known)
            && File.Exists(known))
        {
            path = known;
            return true;
        }
        path = "";
        return false;
    }

    private static void CopyImageFileToClipboard(string path)
    {
        try
        {
            var img = ScreenCaptureService.TryLoadImage(path);
            if (img != null)
                Clipboard.SetImage(img);
        }
        catch (Exception ex)
        {
            AppDialog.Show($"Copy failed: {ex.Message}", "TS3 Messenger", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static string SaveAsSuggestedFileName(ChatMessage m)
    {
        if (m.IsSnapshot && !m.IsMine)
            return SnapshotPaths.ReceivedSaveAsFileName(m.SentAt);
        return Path.GetFileName(m.FileName);
    }

    private void SaveImageFileAs(string sourcePath, ChatMessage m)
    {
        var suggested = SaveAsSuggestedFileName(m);
        var dlg = new SaveFileDialog { FileName = suggested, Filter = "PNG|*.png|JPEG|*.jpg;*.jpeg|All files|*.*" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            File.Copy(sourcePath, dlg.FileName, overwrite: true);
        }
        catch (Exception ex)
        {
            AppDialog.Show(UserErrorMessages.ForUi(ex, "save"), "TS3 Messenger",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private static string DeliveryLabel(ChatMessage m) =>
        m.DeliveryState switch
        {
            MessageDeliveryState.Pending => "✓",
            MessageDeliveryState.Sent => "✓",
            MessageDeliveryState.Delivered => "✓",
            MessageDeliveryState.Read => "✓✓",
            _ => "",
        };

    private async void OnSend(object sender, RoutedEventArgs e) => await SendCurrentAsync();

    private async Task SendCurrentAsync()
    {
        if (_currentRoomId == null || _selected == null) return;
        var text = ComposeInputHelper.GetMessageText(ComposeBox);
        if (text.Length == 0)
            return;

        if (text.Length > 0)
        {
            if (_editingMessage != null)
            {
                QueueMessageEdit(_editingMessage, text);
                ComposeInputHelper.Clear(ComposeBox);
                ClearComposeMode();
                return;
            }

            var clientId = Guid.NewGuid().ToString("N");
            var body = text;
            if (_replyTo != null)
            {
                body = ChatHistoryClipboard.FormatReplyQuote(_replyTo, _me.login_id, PeerLoginId())
                       + "\n\n"
                       + text;
                ClearReply();
            }

            try
            {
                await SendTextToRoomAsync(_currentRoomId, body, clientId, renderIfCurrent: true);
                ComposeInputHelper.Clear(ComposeBox);
            }
            catch (Exception ex)
            {
                AppDialog.Show(
                    UserErrorMessages.ForUi(ex, "send message"),
                    "Send failed",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
                return;
            }
        }
    }

    private void AddMessageIfNew(Ts3ApiClient.JsonMsg row, string plainText, bool isMine)
    {
        if (_messages.Any(m =>
                m.Id == row.id
                || (!string.IsNullOrEmpty(row.client_message_id)
                    && m.ClientMessageId == row.client_message_id)))
            return;
        if (isMine)
            _forceScrollToEnd = true;
        _messages.Add(new ChatMessage
        {
            Id = row.id,
            RoomId = row.room_id,
            SenderUserId = row.sender_user_id,
            ClientMessageId = row.client_message_id,
            Body = row.body,
            PlainText = plainText,
            SentAt = ChatTimestamps.NormalizeUtc(row.sent_at),
            IsMine = isMine,
            DeliveryState = isMine ? MessageDeliveryState.Sent : MessageDeliveryState.Delivered,
        });
        SetLocalContactPreview(row.room_id, plainText, ChatTimestamps.NormalizeUtc(row.sent_at), isMine);
        RefreshNeighborRows(_messages.Count - 1);
        if (isMine || _stickToBottom)
        {
            _stickToBottom = true;
            ScrollMessagesToEnd();
        }
        SchedulePersistCurrentRoomMessages();
    }

    private void SetLocalContactPreview(string roomId, string plainText, DateTime at, bool mine, bool sortAfter = true)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => SetLocalContactPreview(roomId, plainText, at, mine, sortAfter));
            return;
        }

        var norm = ChatIds.NormalizeRoomId(roomId);
        var contact = _contacts.FirstOrDefault(c =>
            !string.IsNullOrEmpty(c.DirectRoomId) && ChatIds.NormalizeRoomId(c.DirectRoomId) == norm);
        if (contact == null)
            return;
        contact.SetPreview(NotificationPreview(plainText), at, mine);
        if (sortAfter)
            SortContactsByRecency();
    }

    private static bool IsUnrecoverableOutboxError(Exception ex)
    {
        var msg = ex.Message;
        return msg.Contains("422", StringComparison.Ordinal)
               || msg.Contains("UnprocessableEntity", StringComparison.OrdinalIgnoreCase)
               || msg.Contains("string_too_long", StringComparison.OrdinalIgnoreCase);
    }

    private bool IsHttpApiAvailable() => Volatile.Read(ref _serverOnline) != 0;

    private bool IsServerUnreachable() =>
        Volatile.Read(ref _serverOnline) == 0 || !_ws.IsConnected;

    private void SchedulePersistCurrentRoomMessages()
    {
        if (string.IsNullOrEmpty(_currentRoomId))
            return;
        _persistDebounce ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _persistDebounce.Tick -= OnPersistDebounceTick;
        _persistDebounce.Tick += OnPersistDebounceTick;
        _persistDebounce.Stop();
        _persistDebounce.Start();
    }

    private void OnPersistDebounceTick(object? sender, EventArgs e)
    {
        _persistDebounce?.Stop();
        FlushPersistCurrentRoomMessages();
    }

    private void FlushPersistCurrentRoomMessages()
    {
        _persistDebounce?.Stop();
        PersistCurrentRoomMessagesCore();
    }

    private void PersistCurrentRoomMessages()
    {
        PersistCurrentRoomMessagesCore();
    }

    private void PersistCurrentRoomMessagesCore()
    {
        if (string.IsNullOrEmpty(_currentRoomId))
            return;
        var roomId = _currentRoomId;
        var snapshot = WithoutOrphanLocalFileCards(_messages.ToList());
        var retired = _retiredFileMessageIds.ToArray();
        _ = Task.Run(() =>
        {
            try
            {
                var merged = ChatLocalHistoryHelper.MergeAndSort(
                    _offline.LoadRoomMessages(roomId),
                    snapshot);
                merged.RemoveAll(m => retired.Any(id =>
                    string.Equals(id, m.Id, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(id, m.FileTransferId, StringComparison.OrdinalIgnoreCase)));
                _offline.SaveRoomMessages(roomId, merged);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"로컬 이력 저장 실패 ({roomId}): {ex.Message}");
            }
        });
    }

    private void ApplyLanPresenceToContacts()
    {
        if (_lan == null)
            return;
        foreach (var contact in _contacts)
        {
            if (contact.IsGroup)
                continue;
            if (_lan.IsPeerFresh(contact.Id))
                contact.Online = true;
        }
    }

    private List<string> RecipientsForRoom(string roomId)
    {
        var norm = ChatIds.NormalizeRoomId(roomId);
        var group = _contacts.FirstOrDefault(c =>
            c.IsGroup && ChatIds.NormalizeRoomId(c.DirectRoomId ?? "") == norm);
        if (group != null)
        {
            var members = _offline.LoadMembers(norm);
            if (members.Count == 0)
            {
                return _contacts
                    .Where(c => !c.IsGroup && (_lan?.IsPeerFresh(c.Id) ?? false))
                    .Select(c => c.Id)
                    .ToList();
            }

            return members
                .Select(m => ChatIds.NormalizeUserId(m.UserId))
                .Where(id => id != ChatIds.NormalizeUserId(_me.id))
                .ToList();
        }

        var peer = _contacts.FirstOrDefault(c =>
            !c.IsGroup && ChatIds.NormalizeRoomId(c.DirectRoomId ?? "") == norm);
        return peer == null ? [] : [peer.Id];
    }

    private string? FallbackLanIp(string userId)
    {
        var contact = _contacts.FirstOrDefault(c =>
            !c.IsGroup && ChatIds.NormalizeUserId(c.Id) == ChatIds.NormalizeUserId(userId));
        return string.IsNullOrWhiteSpace(contact?.LanIp) ? null : contact.LanIp;
    }

    private Task SendTextToRoomAsync(
        string roomId,
        string body,
        string clientId,
        bool renderIfCurrent,
        bool deferContactSort = false)
    {
        var room = ChatIds.NormalizeRoomId(roomId);
        var saved = new Ts3ApiClient.JsonMsg
        {
            id = clientId,
            room_id = room,
            sender_user_id = _me.id,
            body = body,
            client_message_id = clientId,
            sent_at = DateTime.UtcNow,
        };

        if (renderIfCurrent && ChatIds.NormalizeRoomId(_currentRoomId ?? "") == room)
        {
            AddMessageIfNew(saved, body, true);
        }
        else
        {
            SetLocalContactPreview(
                room,
                body,
                ChatTimestamps.NormalizeUtc(saved.sent_at),
                mine: true,
                sortAfter: !deferContactSort);
            var cached = _offline.LoadRoomMessages(room);
            if (!cached.Any(m => m.Id == saved.id || m.ClientMessageId == clientId))
            {
                cached.Add(new ChatMessage
                {
                    Id = saved.id,
                    RoomId = room,
                    SenderUserId = saved.sender_user_id,
                    ClientMessageId = clientId,
                    Body = body,
                    PlainText = body,
                    SentAt = ChatTimestamps.NormalizeUtc(saved.sent_at),
                    IsMine = true,
                    DeliveryState = MessageDeliveryState.Sent,
                });
                _offline.SaveRoomMessages(room, cached);
            }
        }

        if (saved.id == clientId)
        {
            _offline.Enqueue(new OfflineOutboxItem
            {
                Kind = "message",
                RoomId = room,
                ClientMessageId = clientId,
                SenderUserId = _me.id,
                Body = body,
                SentAt = ChatTimestamps.NormalizeUtc(saved.sent_at),
            });
            var sentAt = ChatTimestamps.NormalizeUtc(saved.sent_at);
            _ = SendLanChatAsync(room, body, clientId, sentAt);
            _ = SyncOutboxAsync();
        }

        return Task.CompletedTask;
    }

    private void QueueMessageEdit(ChatMessage message, string text)
    {
        message.Body = text;
        message.PlainText = ChatPlaintext.Display(text);
        message.EditedAt = DateTime.UtcNow;
        RenderMessages();
        if (!string.IsNullOrEmpty(_currentRoomId))
            SetLocalContactPreview(_currentRoomId, message.PlainText, message.SentAt, mine: true);
        SchedulePersistCurrentRoomMessages();
        var clientId = string.IsNullOrEmpty(message.ClientMessageId) ? message.Id : message.ClientMessageId;
        _offline.Enqueue(new OfflineOutboxItem
        {
            Kind = "edit",
            RoomId = ChatIds.NormalizeRoomId(message.RoomId ?? _currentRoomId ?? ""),
            ClientMessageId = clientId,
            MessageId = message.Id,
            SenderUserId = _me.id,
            Body = text,
            SentAt = message.SentAt,
        });
        _ = SyncOutboxAsync();
    }

    private async Task SendLanChatAsync(string roomId, string body, string clientId, DateTime sentAt)
    {
        if (_lan == null)
            return;
        var recipients = RecipientsForRoom(roomId);
        await _lan.SendToUsersAsync(
            recipients,
            new LanEnvelope
            {
                Type = "chat",
                RoomId = roomId,
                SenderUserId = _me.id,
                ClientMessageId = clientId,
                Body = body,
                SentAt = sentAt,
            },
            recipients.Count == 1 ? FallbackLanIp(recipients[0]) : null);
    }

    private async Task SendLanReadAsync(string roomId, string messageId)
    {
        if (_lan == null || string.IsNullOrEmpty(messageId))
            return;
        var recipients = RecipientsForRoom(roomId);
        if (recipients.Count == 0)
            return;
        await _lan.SendToUsersAsync(
            recipients,
            new LanEnvelope
            {
                Type = "read",
                RoomId = ChatIds.NormalizeRoomId(roomId),
                SenderUserId = _me.id,
                MessageId = messageId,
            },
            recipients.Count == 1 ? FallbackLanIp(recipients[0]) : null);
    }

    private async Task RequestFilePunchBothAsync(string roomId, string transferId)
    {
        await _ws.RequestFilePunchAsync(roomId, transferId);
        if (_lan == null)
            return;
        var sender = _messages.FirstOrDefault(m => m.FileTransferId == transferId)?.SenderUserId;
        if (string.IsNullOrEmpty(sender))
            sender = RecipientsForRoom(roomId).FirstOrDefault();
        if (string.IsNullOrEmpty(sender))
            return;
        await _lan.SendToUsersAsync(
            [sender],
            new LanEnvelope
            {
                Type = "file_punch_request",
                RoomId = ChatIds.NormalizeRoomId(roomId),
                SenderUserId = _me.id,
                TransferId = transferId,
            },
            FallbackLanIp(sender));
    }

    private async Task SyncOutboxAsync()
    {
        if (Interlocked.Exchange(ref _outboxSyncing, 1) == 1)
            return;
        try
        {
            foreach (var item in _offline.LoadOutbox().ToList())
            {
                try
                {
                    if (item.Kind == "file")
                    {
                        if (string.IsNullOrEmpty(item.TransferId))
                            continue;
                        await _api.CreateFileTransferAsync(
                            item.RoomId,
                            item.FileName ?? "file",
                            item.FileSize,
                            item.Mime,
                            item.Caption,
                            item.IsFolder,
                            item.Items);
                        _offline.RemoveOutboxTransfer(item.TransferId);
                        continue;
                    }

                    if (!string.IsNullOrEmpty(item.SenderUserId)
                        && ChatIds.NormalizeUserId(item.SenderUserId) != ChatIds.NormalizeUserId(_me.id))
                    {
                        if (!string.IsNullOrEmpty(item.ClientMessageId))
                        {
                            if (item.Kind == "edit")
                                _offline.RemoveOutboxEdit(item.ClientMessageId);
                            else
                                _offline.RemoveOutboxMessage(item.ClientMessageId);
                        }
                        continue;
                    }

                    if (item.Kind == "edit")
                    {
                        if (!await SyncQueuedEditAsync(item))
                            return;
                        continue;
                    }

                    if (string.IsNullOrEmpty(item.ClientMessageId))
                        continue;
                    if (item.Body.Length > 8000)
                    {
                        AppLog.Warn($"아웃박스 제거: 8000자 초과 ({item.ClientMessageId})");
                        _offline.RemoveOutboxMessage(item.ClientMessageId);
                        continue;
                    }

                    var saved = await _api.PostMessageAsync(
                        item.RoomId, item.Body, item.ClientMessageId, item.SentAt);
                    _offline.RemoveOutboxMessage(item.ClientMessageId);
                    if (!string.IsNullOrEmpty(saved.id))
                    {
                        var roomId = item.RoomId;
                        var clientId = item.ClientMessageId;
                        var serverId = saved.id;
                        await Dispatcher.InvokeAsync(() => AdoptServerMessageId(roomId, clientId, serverId));
                    }
                }
                catch (Exception ex)
                {
                    if (IsUnrecoverableOutboxError(ex) && !string.IsNullOrEmpty(item.ClientMessageId))
                    {
                        AppLog.Warn($"아웃박스 제거(재시도 불가): {ex.Message}");
                        if (item.Kind == "message")
                            _offline.RemoveOutboxMessage(item.ClientMessageId);
                        else if (!string.IsNullOrEmpty(item.TransferId))
                            _offline.RemoveOutboxTransfer(item.TransferId);
                        continue;
                    }

                    AppLog.Warn($"아웃박스 동기화 보류: {ex.Message}");
                    return;
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _outboxSyncing, 0);
        }
    }

    private async Task<bool> SyncQueuedEditAsync(OfflineOutboxItem item)
    {
        var id = ResolveEditTargetId(item);
        if (!IsServerMessageId(id))
        {
            var waitingForSend = _offline.LoadOutbox().Any(x =>
                x.Kind == "message" && x.ClientMessageId == item.ClientMessageId);
            if (waitingForSend)
                return false;
            _offline.RemoveOutboxEdit(item.ClientMessageId);
            return true;
        }

        try
        {
            await _api.PatchMessageAsync(item.RoomId, id!, item.Body);
            _offline.RemoveOutboxEdit(item.ClientMessageId);
            return true;
        }
        catch (Exception ex) when (ex.Message.Contains("404", StringComparison.Ordinal))
        {
            AppLog.Warn($"메시지 수정 보류: {ex.Message}");
            return false;
        }
    }

    private string? ResolveEditTargetId(OfflineOutboxItem item)
    {
        if (IsServerMessageId(item.MessageId))
            return item.MessageId;
        var row = _offline.LoadRoomMessages(item.RoomId).FirstOrDefault(m =>
            m.ClientMessageId == item.ClientMessageId || m.Id == item.ClientMessageId);
        if (row != null && IsServerMessageId(row.Id))
            return row.Id;
        return item.MessageId;
    }

    private static bool IsServerMessageId(string? id) =>
        !string.IsNullOrEmpty(id) && Guid.TryParse(id, out _) && id.Contains('-');

    private void AdoptServerMessageId(string roomId, string clientId, string serverId)
    {
        if (!IsServerMessageId(serverId) || string.Equals(clientId, serverId, StringComparison.OrdinalIgnoreCase))
            return;
        _serverIdsByClientId[clientId] = (ChatIds.NormalizeRoomId(roomId), serverId);
        var live = _messages.FirstOrDefault(m =>
            string.Equals(m.ClientMessageId, clientId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(m.Id, clientId, StringComparison.OrdinalIgnoreCase));
        if (live != null)
        {
            live.Id = serverId;
            if (live.IsMine
                && _pendingReadIds.Remove(serverId)
                && live.DeliveryState < MessageDeliveryState.Read)
            {
                live.DeliveryState = MessageDeliveryState.Read;
                RedrawAfterDeliveryChange();
            }
        }
        var cached = _offline.LoadRoomMessages(roomId);
        var row = cached.FirstOrDefault(m =>
            string.Equals(m.ClientMessageId, clientId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(m.Id, clientId, StringComparison.OrdinalIgnoreCase));
        if (row == null || string.Equals(row.Id, serverId, StringComparison.OrdinalIgnoreCase))
            return;
        row.Id = serverId;
        _offline.SaveRoomMessages(roomId, cached);
    }

    private void OnLanPeersChanged()
    {
        _lanPresenceDebounce ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        _lanPresenceDebounce.Tick -= OnLanPresenceDebounceTick;
        _lanPresenceDebounce.Tick += OnLanPresenceDebounceTick;
        _lanPresenceDebounce.Stop();
        _lanPresenceDebounce.Start();
    }

    private void OnLanPresenceDebounceTick(object? sender, EventArgs e)
    {
        _lanPresenceDebounce?.Stop();
        ApplyLanPresenceToContacts();
    }

    private void OnLanPacket(LanEnvelope env) =>
        Dispatcher.BeginInvoke(() => _ = HandleLanPacketAsync(env));

    private async Task HandleLanPacketAsync(LanEnvelope env)
    {
        try
        {
            switch (env.Type)
            {
                case "chat":
                    await OnLanChatAsync(env);
                    break;
                case "file_offer":
                    await OnLanFileOfferAsync(env);
                    break;
                case "file_punch":
                    await OnFilePunch(LanPunchElement(env));
                    break;
                case "file_punch_request":
                    if (!string.IsNullOrEmpty(env.TransferId))
                        await TryResumeOutgoingTransferAsync(env.TransferId);
                    break;
                case "delivered":
                    if (!string.IsNullOrEmpty(env.MessageId))
                        UpdateDelivery(env.MessageId, MessageDeliveryState.Delivered);
                    break;
                case "read":
                    if (!string.IsNullOrEmpty(env.MessageId))
                        ApplyPeerReadReceiptUpTo(env.MessageId);
                    break;
                case "history_clear":
                    if (!string.IsNullOrEmpty(env.RoomId))
                        OnHistoryCleared(JsonSerializer.SerializeToElement(new { room_id = env.RoomId }));
                    break;
                case "message_hidden":
                    if (!string.IsNullOrEmpty(env.RoomId) && !string.IsNullOrEmpty(env.MessageId))
                        OnMessageHidden(JsonSerializer.SerializeToElement(new { room_id = env.RoomId, message_id = env.MessageId }));
                    break;
                case "file_transfer_hidden":
                    if (!string.IsNullOrEmpty(env.RoomId) && !string.IsNullOrEmpty(env.TransferId))
                        OnFileTransferHidden(JsonSerializer.SerializeToElement(new { room_id = env.RoomId, transfer_id = env.TransferId }));
                    break;
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"LAN 패킷 처리: {ex.Message}");
        }
    }

    private static JsonElement LanPunchElement(LanEnvelope env)
    {
        var payload = new
        {
            room_id = env.RoomId,
            transfer_id = env.TransferId,
            host = env.Host,
            port = env.Port,
            target_user_id = env.TargetUserId,
        };
        return JsonSerializer.SerializeToElement(payload);
    }

    private async Task OnLanChatAsync(LanEnvelope env)
    {
        var roomId = ChatIds.NormalizeRoomId(env.RoomId);
        var clientId = env.ClientMessageId ?? env.MessageId ?? Guid.NewGuid().ToString("N");
        var sender = ChatIds.NormalizeUserId(env.SenderUserId);
        if (sender == ChatIds.NormalizeUserId(_me.id))
            return;
        var firstDelivery = MarkIncomingMessageOnce(env.MessageId, clientId);
        var body = env.Body ?? "";
        var plain = ChatPlaintext.Display(body);
        var sentAt = env.SentAt == default ? DateTime.UtcNow : ChatTimestamps.NormalizeUtc(env.SentAt);

        if (roomId == ChatIds.NormalizeRoomId(_currentRoomId ?? "")
            && _messages.Any(m => SameIncomingMessage(m, env.MessageId, clientId)))
            return;

        var cached = _offline.LoadRoomMessages(roomId);
        var savedCopy = cached.FirstOrDefault(m => SameIncomingMessage(m, env.MessageId, clientId));
        if (savedCopy != null)
        {
            if (roomId == ChatIds.NormalizeRoomId(_currentRoomId ?? "")
                && !_messages.Any(m => SameIncomingMessage(m, savedCopy.Id, savedCopy.ClientMessageId)))
            {
                _messages.Add(savedCopy);
                RenderMessages();
            }

            return;
        }
        var storedId = clientId;
        if (_serverIdsByClientId.TryGetValue(clientId, out var knownServer)
            && knownServer.RoomId == roomId
            && IsServerMessageId(knownServer.ServerId))
            storedId = knownServer.ServerId;
        var row = new ChatMessage
        {
            Id = storedId,
            RoomId = roomId,
            SenderUserId = sender,
            ClientMessageId = clientId,
            Body = body,
            PlainText = plain,
            SentAt = sentAt,
            IsMine = false,
            DeliveryState = MessageDeliveryState.Delivered,
        };
        cached.Add(row);
        _offline.SaveRoomMessages(roomId, cached);

        if (roomId == ChatIds.NormalizeRoomId(_currentRoomId ?? ""))
        {
            if (!_messages.Any(m => m.ClientMessageId == clientId || m.Id == clientId))
            {
                _messages.Add(row);
                SetLocalContactPreview(roomId, plain, sentAt, mine: false);
                RenderMessages();
            }
        }
        else
        {
            SetLocalContactPreview(roomId, plain, sentAt, mine: false);
            if (firstDelivery)
            {
                BumpUnreadForRoom(roomId);
                NotifyIncomingChat(roomId, sender, plain);
            }
        }

        if (_lan != null)
        {
            await _lan.SendToUsersAsync(
                [sender],
                new LanEnvelope
                {
                    Type = "delivered",
                    RoomId = roomId,
                    SenderUserId = _me.id,
                    MessageId = clientId,
                },
                FallbackLanIp(sender));
            if (IsChatRoomInView(roomId))
            {
                await SendLanReadAsync(roomId, clientId);
                ZeroUnreadForRoom(roomId);
            }
        }
    }

    private async Task OnLanFileOfferAsync(LanEnvelope env)
    {
        if (_lan == null || string.IsNullOrEmpty(env.TransferId))
            return;
        var doc = _lan.BuildTransferJson(env);
        await OnFileTransferEvent(doc);
    }

    private async Task CreateOrLanFileTransferAsync(
        string room,
        string fileName,
        long size,
        string? mime,
        string? caption,
        bool isFolder,
        IReadOnlyList<TransferItem>? items,
        Func<string, JsonElement, Task> afterCreate)
    {
        var itemList = items?.ToList() ?? [];
        var recipients = RecipientsForRoom(room);
        if (IsServerUnreachable())
        {
            await OfferFileOnLanAsync(room, fileName, size, mime, caption, isFolder, itemList, recipients, afterCreate);
            return;
        }

        var localId = Guid.NewGuid().ToString("N");
        var localDoc = _lan?.BuildOutgoingTransferJson(
                localId, room, fileName, size, mime, caption, isFolder, itemList, recipients)
            ?? JsonSerializer.SerializeToElement(new { id = localId, room_id = room });
        await afterCreate(localId, localDoc);
        _ = RegisterFileOnServerAsync(
            room, fileName, size, mime, caption, isFolder, itemList, recipients, localId);
    }

    private async Task RegisterFileOnServerAsync(
        string room,
        string fileName,
        long size,
        string? mime,
        string? caption,
        bool isFolder,
        List<TransferItem> itemList,
        List<string> recipients,
        string localId)
    {
        try
        {
            var doc = await _api.CreateFileTransferAsync(room, fileName, size, mime, caption, isFolder, itemList);
            var serverId = doc.GetProperty("id").GetString();
            if (string.IsNullOrEmpty(serverId))
                return;
            await Dispatcher.InvokeAsync(() =>
            {
                RetargetSenderTransfer(localId, serverId);
                UpsertFileMessage(doc);
            });
        }
        catch (Exception ex)
        {
            AppLog.Warn($"서버 파일 전송 실패, LAN으로 보냄: {ex.Message}");
            await Dispatcher.InvokeAsync(() =>
                OfferFileOnLanAsync(room, fileName, size, mime, caption, isFolder, itemList, recipients, null, localId));
        }
    }

    private async Task OfferFileOnLanAsync(
        string room,
        string fileName,
        long size,
        string? mime,
        string? caption,
        bool isFolder,
        List<TransferItem> itemList,
        List<string> recipients,
        Func<string, JsonElement, Task>? afterCreate,
        string? transferId = null)
    {
        transferId ??= Guid.NewGuid().ToString("N");
        if (afterCreate != null)
        {
            var doc = _lan?.BuildOutgoingTransferJson(
                    transferId, room, fileName, size, mime, caption, isFolder, itemList, recipients)
                ?? JsonSerializer.SerializeToElement(new { id = transferId, room_id = room });
            await afterCreate(transferId, doc);
        }

        _offline.Enqueue(new OfflineOutboxItem
        {
            Kind = "file",
            RoomId = ChatIds.NormalizeRoomId(room),
            TransferId = transferId,
            FileName = fileName,
            FileSize = size,
            Mime = mime,
            Caption = caption,
            IsFolder = isFolder,
            IsSnapshot = SnapshotTransferHelper.IsSnapshotFileName(fileName),
            Items = itemList,
            SentAt = DateTime.UtcNow,
            SenderUserId = _me.id,
        });
        if (_lan == null)
            return;
        await _lan.SendToUsersAsync(
            recipients,
            new LanEnvelope
            {
                Type = "file_offer",
                RoomId = ChatIds.NormalizeRoomId(room),
                SenderUserId = _me.id,
                TransferId = transferId,
                FileName = fileName,
                FileSize = size,
                Mime = mime,
                Caption = caption,
                IsFolder = isFolder,
                IsSnapshot = SnapshotTransferHelper.IsSnapshotFileName(fileName),
                Items = itemList,
                SentAt = DateTime.UtcNow,
            },
            recipients.Count == 1 ? FallbackLanIp(recipients[0]) : null);
    }

    private void TryClaimLocalSenderTransfer(string serverId, string? fileName)
    {
        if (_transferStore.GetSender(serverId) != null || _senderFilePaths.ContainsKey(serverId))
            return;
        var pending = _messages.Where(m =>
            m.IsMine
            && IsLocalTransferId(m.FileTransferId)
            && (fileName == null || string.Equals(m.FileName, fileName, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        if (pending.Count != 1 || string.IsNullOrEmpty(pending[0].FileTransferId))
            return;
        RetargetSenderTransfer(pending[0].FileTransferId!, serverId);
    }

    private static bool IsLocalTransferId(string? id) =>
        !string.IsNullOrEmpty(id) && Guid.TryParse(id, out _) && !id.Contains('-');

    private void RetargetSenderTransfer(string fromId, string toId)
    {
        if (string.IsNullOrEmpty(fromId)
            || string.IsNullOrEmpty(toId)
            || string.Equals(fromId, toId, StringComparison.OrdinalIgnoreCase))
            return;

        void Move<T>(IDictionary<string, T> map)
        {
            if (!map.Remove(fromId, out var value))
                return;
            map[toId] = value;
        }

        Move(_senderFilePaths);
        Move(_ephemeralSendPayloads);
        Move(_folderSnapshotRoots);
        Move(_transferLocalPaths);
        Move(_transferRoomIds);
        Move(_transferSizes);
        Move(_transferRecipients);
        _groupSend.Retarget(fromId, toId);

        var sender = _transferStore.GetSender(fromId);
        if (sender != null)
        {
            _transferStore.Remove(fromId);
            sender.TransferId = toId;
            _transferStore.SetSender(sender);
        }

        var message = _messages.FirstOrDefault(m =>
            string.Equals(m.FileTransferId, fromId, StringComparison.OrdinalIgnoreCase));
        if (message != null)
        {
            message.FileTransferId = toId;
            if (string.Equals(message.Id, "file:" + fromId, StringComparison.OrdinalIgnoreCase))
                message.Id = "file:" + toId;
        }
        _retiredFileMessageIds.Add(fromId);
        _retiredFileMessageIds.Add("file:" + fromId);
        RemoveMessagesWhere(m =>
            string.Equals(m.FileTransferId, fromId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(m.Id, "file:" + fromId, StringComparison.OrdinalIgnoreCase));
        var holders = _messages.Where(m =>
            m.IsFileTransfer
            && string.Equals(m.FileTransferId, toId, StringComparison.OrdinalIgnoreCase)).ToList();
        if (holders.Count < 2)
            return;
        var keep = holders.FirstOrDefault(m => m.FileStatus is not ("pending" or "queued")) ?? holders[0];
        foreach (var extra in holders)
        {
            if (!ReferenceEquals(extra, keep))
                _messages.Remove(extra);
        }
    }

    private async void OnSnapshotButtonClick(object sender, RoutedEventArgs e)
    {
        if (_currentRoomId == null)
        {
            AppDialog.Show("Select a chat before sending a snapshot.", "TS3 Messenger",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var path = await CaptureSnapshotFileAsync();
        if (!string.IsNullOrEmpty(path))
            await SendSnapshotFileAsync(path);
    }

    private async Task<string?> CaptureSnapshotFileAsync()
    {
        EmojiPopup.IsOpen = false;
        var priorState = WindowState;
        Hide();
        await Task.Delay(120);
        RegionCaptureWindow? capture = null;
        try
        {
            capture = new RegionCaptureWindow();
            if (capture.ShowDialog() != true || capture.SelectedRegionScreenPixels is not { } screen)
                return null;

            var outputPath = SnapshotPaths.CreateTempCapturePath();
            ScreenCaptureService.SaveRegionAsPng(screen.X, screen.Y, screen.Width, screen.Height, outputPath);

            Show();
            WindowState = priorState;
            Activate();

            return OpenSnapshotEditorDialog(outputPath);
        }
        catch (Exception ex)
        {
            AppDialog.Show(UserErrorMessages.ForUi(ex, "snapshot"), "TS3 Messenger",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        finally
        {
            Show();
            WindowState = priorState;
            Activate();
            capture?.Close();
        }
    }

    private string? OpenSnapshotEditorDialog(string imagePath)
    {
        var editor = new SnapshotAnnotateWindow(imagePath) { Owner = this };
        if (editor.ShowDialog() == true && !string.IsNullOrEmpty(editor.ResultPath))
            return editor.ResultPath;
        return null;
    }

    private async Task SendSnapshotFromPastedImageAsync(string tempImagePath)
    {
        if (_currentRoomId == null)
        {
            AppDialog.Show("Select a chat before sending a snapshot.", "TS3 Messenger",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        EmojiPopup.IsOpen = false;
        try
        {
            var editedPath = OpenSnapshotEditorDialog(tempImagePath);
            if (!string.IsNullOrEmpty(editedPath))
                await SendSnapshotFileAsync(editedPath);
        }
        catch (Exception ex)
        {
            AppDialog.Show(UserErrorMessages.ForUi(ex, "snapshot"), "TS3 Messenger",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task SendSnapshotFileAsync(string capturePath, string? roomId = null)
    {
        var room = roomId ?? _currentRoomId;
        if (string.IsNullOrEmpty(room)) return;
        var info = new FileInfo(capturePath);
        if (!info.Exists)
            return;
        if (info.Length > FileTransferLimits.MaxFileSizeBytes)
        {
            AppDialog.Show($"Snapshot is too large (max {FileTransferLimits.MaxFileSizeLabel})",
                "TS3 Messenger", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        try
        {
            await CreateOrLanFileTransferAsync(
                room,
                info.Name,
                info.Length,
                SnapshotTransferHelper.MimeType,
                null,
                false,
                [new TransferItem { Path = info.Name, Size = info.Length }],
                async (transferId, doc) =>
                {
                    _transferRoomIds[transferId] = ChatIds.NormalizeRoomId(room);
                    var persisted = SnapshotPaths.TryPersistTransferFile(transferId, info.Name, capturePath);
                    var sendPath = persisted ?? capturePath;
                    _senderFilePaths[transferId] = sendPath;
                    _transferLocalPaths[transferId] = sendPath;
                    _ephemeralSendPayloads[transferId] = new FileSendPayload
                    {
                        LocalPath = sendPath,
                        TransferFileName = info.Name,
                        Size = info.Length,
                        DeleteWhenDone = persisted == null,
                    };
                    _transferStore.SetSender(new SenderTransferState
                    {
                        TransferId = transferId,
                        LocalPaths = [sendPath],
                        Sizes = [info.Length],
                    });
                    if (ChatIds.NormalizeRoomId(room) == ChatIds.NormalizeRoomId(_currentRoomId ?? ""))
                        UpsertFileMessage(doc, "pending", localImagePath: sendPath);
                    else
                        SetLocalContactPreview(room, "📷 Snapshot", DateTime.UtcNow, true);
                    await Task.CompletedTask;
                });
        }
        catch (Exception ex)
        {
            if (roomId == null)
            {
                AppDialog.Show(UserErrorMessages.ForUi(ex, "snapshot send"), "TS3 Messenger",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            throw;
        }
    }

    private async void OnPlusButtonClick(object sender, RoutedEventArgs e)
    {
        if (_currentRoomId == null)
        {
            AppDialog.Show("Select a chat before attaching files.", "TS3 Messenger",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var picker = new Windows.FileFolderPickerWindow { Owner = this };
        if (picker.ShowDialog() != true || picker.SelectedPaths.Count == 0)
            return;

        await PromptAndSendFilesFromPathsAsync(picker.SelectedPaths);
    }

    private void OnEmojiPickerToggle(object sender, RoutedEventArgs e)
    {
        EmojiPopup.IsOpen = !EmojiPopup.IsOpen;
    }

    private void OnEmojiPicked(object? sender, string emoji)
    {
        InsertAtCaret(emoji);
        ComposeBox.Focus();
    }

    private void OnComposePasting(object sender, DataObjectPastingEventArgs e)
    {
        if (ClipboardImageSave.TrySaveFromDataObject(e.DataObject, out var imagePath))
        {
            e.CancelCommand();
            var path = imagePath;
            Dispatcher.BeginInvoke(
                () => _ = SendSnapshotFromPastedImageAsync(path),
                System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            return;
        }

        // Rich clipboard data (RTF from Ctrl+C) bakes in black text. Keep the characters
        // and let the compose box use TextPrimaryBrush.
        if (ReadClipboardText(e.DataObject) is not { Length: > 0 } text)
            return;
        e.CancelCommand();
        var box = (System.Windows.Controls.RichTextBox)ComposeBox;
        var selection = box.Selection;
        selection.Text = text;
        selection.ClearAllProperties();
        box.CaretPosition = selection.End;
    }

    private static string? ReadClipboardText(IDataObject data)
    {
        if (data.GetDataPresent(DataFormats.UnicodeText))
            return data.GetData(DataFormats.UnicodeText) as string;
        if (data.GetDataPresent(DataFormats.Text))
            return data.GetData(DataFormats.Text) as string;
        return null;
    }

    private void InsertAtCaret(string text)
    {
        var selection = ((System.Windows.Controls.RichTextBox)ComposeBox).Selection;
        selection.Text = text;
        ComposeBox.CaretPosition = selection.End;
    }

    private async Task PromptAndSendFilesFromPathsAsync(IEnumerable<string> paths)
    {
        if (_currentRoomId == null) return;
        OutgoingBundle bundle;
        try
        {
            bundle = await FileSendPlanner.FromPathsAsync(paths);
        }
        catch (FileSendPlanException ex)
        {
            AppDialog.Show(ex.Message, "TS3 Messenger", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        catch (Exception ex)
        {
            AppDialog.Show(UserErrorMessages.ForUi(ex, "file preparation"), "TS3 Messenger",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (bundle.TotalSize > FileTransferLimits.MaxFileSizeBytes)
        {
            AppDialog.Show($"Too large to send (max {FileTransferLimits.MaxFileSizeLabel} in total).",
                "TS3 Messenger", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var confirm = new FileSendConfirmWindow(bundle) { Owner = this };
        if (confirm.ShowDialog() != true)
            return;

        try
        {
            await SendBundleAsync(bundle, confirm.Caption);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"파일 Send failed ({bundle.DisplayName}): {ex.Message}");
            AppDialog.Show(UserErrorMessages.ForUi(ex, "file transfer"), "TS3 Messenger",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task SendBundleAsync(OutgoingBundle bundle, string? caption, string? roomId = null)
    {
        var room = roomId ?? _currentRoomId;
        if (string.IsNullOrEmpty(room))
            return;

        string? snapshotRoot = null;
        if (bundle.IsFolder)
        {
            var staged = await FolderSendSnapshot.StageAsync(bundle);
            bundle = staged.Bundle;
            snapshotRoot = staged.Root;
        }

        try
        {
            await SendPreparedBundleAsync(bundle, caption, room, snapshotRoot);
        }
        catch
        {
            if (snapshotRoot != null && !_folderSnapshotRoots.ContainsValue(snapshotRoot))
                FolderSendSnapshot.Delete(snapshotRoot);
            throw;
        }
    }

    private async Task SendPreparedBundleAsync(
        OutgoingBundle bundle, string? caption, string room, string? snapshotRoot)
    {
        var single = bundle.Items.Count == 1 && !bundle.IsFolder ? bundle.Items[0] : null;
        var isSnapshot = single != null && SnapshotTransferHelper.IsSnapshotFileName(bundle.DisplayName);
        var items = bundle.Items.Select(i => new TransferItem { Path = i.RelativePath, Size = i.Size }).ToList();
        await CreateOrLanFileTransferAsync(
            room,
            bundle.DisplayName,
            bundle.TotalSize,
            isSnapshot ? SnapshotTransferHelper.MimeType : null,
            caption,
            bundle.IsFolder,
            items,
            async (transferId, doc) =>
            {
                if (snapshotRoot != null)
                    _folderSnapshotRoots[transferId] = snapshotRoot;
                _transferRoomIds[transferId] = ChatIds.NormalizeRoomId(room);
                _transferStore.SetSender(new SenderTransferState
                {
                    TransferId = transferId,
                    LocalPaths = bundle.Items.Select(i => i.LocalPath).ToList(),
                    Sizes = bundle.Items.Select(i => i.Size).ToList(),
                });
                string? previewPath = null;
                if (single != null)
                {
                    _senderFilePaths[transferId] = single.LocalPath;
                    if (SnapshotTransferHelper.IsImageTransfer(bundle.DisplayName, null, isSnapshot))
                    {
                        previewPath = single.LocalPath;
                        _transferLocalPaths[transferId] = single.LocalPath;
                    }
                }

                if (ChatIds.NormalizeRoomId(room) == ChatIds.NormalizeRoomId(_currentRoomId ?? ""))
                    UpsertFileMessage(doc, "pending", localImagePath: previewPath);
                else
                {
                    var label = isSnapshot
                        ? "📷 Snapshot"
                        : FileTransferLabels.Title(bundle.DisplayName, bundle.Items.Count, bundle.IsFolder);
                    SetLocalContactPreview(room, label, DateTime.UtcNow, true);
                }

                await Task.CompletedTask;
            });
    }

    private void HideFileProgressOverlay()
    {
        FileProgressPanel.Visibility = Visibility.Collapsed;
        FileProgressRing.DataContext = null;
        FileProgressText.Text = "";
    }

    private void OnFileProgress(FileProgress p)
    {
        _ = Dispatcher.BeginInvoke(() =>
        {
            var fileMsg = _messages.FirstOrDefault(m =>
                m.IsFileTransfer && m.FileTransferId == p.TransferId);
            if (fileMsg != null)
            {
                HideFileProgressOverlay();
                if (fileMsg.FileStatus is "paused" or "cancelled" or "completed" or "failed")
                    return;
                fileMsg.FilePercent = p.Percent;
                fileMsg.BytesDone = p.SentBytes;
                if (fileMsg.FileStatus is "pending" or "accepted")
                    fileMsg.FileStatus = "in_progress";
                if (p.Percent >= 100)
                {
                    fileMsg.FilePercent = 100;
                    fileMsg.BytesDone = fileMsg.FileSizeBytes > 0 ? fileMsg.FileSizeBytes : p.SentBytes;
                    if (fileMsg.IsMine && _groupSend.IsGroupTransfer(p.TransferId))
                        ApplySenderGroupSendUi(fileMsg, p.TransferId);
                    else if (!fileMsg.IsMine)
                        fileMsg.FileStatus = "completed";
                    else if (fileMsg.FileStatus is "pending" or "accepted")
                        fileMsg.FileStatus = "in_progress";
                }

                if (_transferViews.TryGetValue(p.TransferId, out var view) && view.Message == fileMsg)
                    UpdateTransferView(view);
                else
                    ScheduleRenderMessages();
                return;
            }
            FileProgressRing.DataContext = p;
            FileProgressText.Text = $"{p.FileName} — {p.Label} ({p.Percent:0}%)";
            FileProgressPanel.Visibility = Visibility.Visible;
            if (p.Percent >= 100)
                HideFileProgressOverlay();
        });
    }

    private void HandleWsEvent(JsonElement ev)
    {
        var type = ev.GetProperty("type").GetString();
        _ = Dispatcher.InvokeAsync(async () =>
        {
            try
            {
                switch (type)
                {
                    case "presence":
                        ApplyServerPresenceFromWs(ev);
                        break;
                    case "group_added":
                        if (ev.TryGetProperty("room_id", out var addedRoom))
                        {
                            var addedId = addedRoom.GetString();
                            if (!string.IsNullOrEmpty(addedId))
                            {
                                await EnsureRoomSubscribedAsync(addedId);
                                await RefreshContactsAsync(scheduleTransferResume: false);
                                var creator = ev.TryGetProperty("created_by_login_id", out var creatorEl)
                                    ? creatorEl.GetString()
                                    : null;
                                NoteGroupCreated(addedId, string.IsNullOrWhiteSpace(creator) ? "A member" : creator);
                                break;
                            }
                        }
                        await RefreshContactsAsync(scheduleTransferResume: false);
                        break;
                    case "group_deleted":
                        if (ev.TryGetProperty("room_id", out var deletedRoom))
                            RemoveGroupLocally(deletedRoom.GetString() ?? "");
                        break;
                    case "message":
                        var msg = ev.GetProperty("message");
                        await OnIncomingMessage(msg);
                        break;
                    case "delivered":
                        ApplyPeerReceipt(ev, MessageDeliveryState.Delivered);
                        break;
                    case "read":
                        ApplyPeerReceipt(ev, MessageDeliveryState.Read);
                        break;
                    case "file_transfer":
                        await OnFileTransferEvent(ev.GetProperty("transfer"));
                        break;
                    case "file_punch":
                        await OnFilePunch(ev);
                        break;
                    case "file_punch_request":
                        if (ev.TryGetProperty("transfer_id", out var tidEl))
                            await TryResumeOutgoingTransferAsync(tidEl.GetString()!);
                        break;
                    case "history_cleared":
                        OnHistoryCleared(ev);
                        break;
                    case "message_hidden":
                        OnMessageHidden(ev);
                        break;
                    case "message_edited":
                        OnMessageEdited(ev);
                        break;
                    case "file_transfer_hidden":
                        OnFileTransferHidden(ev);
                        break;
                }
            }
            catch (Exception ex)
            {
                AppLog.Error("WS 이벤트 처리", ex);
            }
        });
    }

    private void OnHistoryCleared(JsonElement ev)
    {
        var roomId = ChatIds.NormalizeRoomId(ev.GetProperty("room_id").GetString() ?? "");
        _offline.ClearRoomMessages(roomId);
        if (roomId != ChatIds.NormalizeRoomId(_currentRoomId ?? "")) return;
        _messages.Clear();
        _hasMoreOlderMessages = false;
        _senderFilePaths.Clear();
        _recipientSavePaths.Clear();
        _senderTransferStarted.Clear();
        RenderMessages();
    }

    private void OnMessageHidden(JsonElement ev)
    {
        var roomId = ChatIds.NormalizeRoomId(ev.GetProperty("room_id").GetString() ?? "");
        var messageId = ev.GetProperty("message_id").GetString();
        if (string.IsNullOrEmpty(messageId)) return;
        _offline.RemoveMessageFromRoom(roomId, messageId);
        if (roomId != ChatIds.NormalizeRoomId(_currentRoomId ?? "")) return;
        RemoveMessagesWhere(m => m.Id == messageId);
        RenderMessages();
    }

    private void OnMessageEdited(JsonElement ev)
    {
        if (!ev.TryGetProperty("message", out var msgEl)) return;
        var roomId = ChatIds.NormalizeRoomId(msgEl.GetProperty("room_id").GetString() ?? "");
        if (roomId != ChatIds.NormalizeRoomId(_currentRoomId ?? "")) return;
        var id = msgEl.GetProperty("id").GetString();
        if (string.IsNullOrEmpty(id)) return;
        var body = msgEl.GetProperty("body").GetString() ?? "";
        DateTime? editedAt = null;
        if (msgEl.TryGetProperty("edited_at", out var editedEl)
            && editedEl.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(editedEl.GetString()))
        {
            editedAt = ChatTimestamps.ParseJsonInstant(editedEl);
        }

        var existing = _messages.FirstOrDefault(m => m.Id == id);
        if (existing == null) return;
        existing.Body = body;
        existing.PlainText = ChatPlaintext.Display(body);
        existing.EditedAt = editedAt;
        RenderMessages();
        ScheduleDebouncedContactsRefresh(scheduleTransferResume: false);
    }

    private void ApplyMessageEdit(Ts3ApiClient.JsonMsg saved)
    {
        var existing = _messages.FirstOrDefault(m => m.Id == saved.id);
        if (existing == null) return;
        existing.Body = saved.body;
        existing.PlainText = ChatPlaintext.Display(saved.body);
        existing.EditedAt = saved.edited_at.HasValue
            ? ChatTimestamps.NormalizeUtc(saved.edited_at.Value)
            : DateTime.UtcNow;
        RenderMessages();
        SetLocalContactPreview(_currentRoomId!, existing.PlainText, existing.SentAt, mine: true);
        ScheduleDebouncedContactsRefresh(scheduleTransferResume: false);
    }

    private void OnFileTransferHidden(JsonElement ev)
    {
        var roomId = ChatIds.NormalizeRoomId(ev.GetProperty("room_id").GetString() ?? "");
        var transferId = ev.GetProperty("transfer_id").GetString();
        if (string.IsNullOrEmpty(transferId)) return;
        AbortLocalFileTransfer(transferId);
        var completed = _transferViewerStatus.GetValueOrDefault(transferId) == "completed"
                        || _messages.Any(m => m.FileTransferId == transferId && m.FileStatus == "completed");
        if (!completed)
            DeletePartialReceivedFiles(transferId);
        CleanupSenderTransfer(transferId);
        _transferStore.Remove(transferId);
        _recipientSavePaths.Remove(transferId);
        _offline.RemoveFileTransfersFromAllRooms([transferId]);
        if (roomId != ChatIds.NormalizeRoomId(_currentRoomId ?? "")) return;
        RemoveMessagesWhere(m => m.FileTransferId == transferId);
        _selectedMessageIds.Remove($"file:{transferId}");
        RenderMessages();
    }

    private async Task OnIncomingMessage(JsonElement msg)
    {
        var roomId = ChatIds.NormalizeRoomId(msg.GetProperty("room_id").GetString()!);
        var body = msg.GetProperty("body").GetString()!;
        var sender = ChatIds.NormalizeUserId(msg.GetProperty("sender_user_id").GetString()!);
        var plain = ChatPlaintext.Display(body);
        var id = msg.GetProperty("id").GetString()!;
        var clientId = msg.TryGetProperty("client_message_id", out var cidEl)
            ? cidEl.GetString()
            : null;
        var isMine = sender == ChatIds.NormalizeUserId(_me.id);
        if (isMine)
            return;
        var firstDelivery = MarkIncomingMessageOnce(id, clientId);
        if (!string.IsNullOrEmpty(clientId))
        {
            _offline.RemoveOutboxMessage(clientId);
            AdoptServerMessageId(roomId, clientId, id);
        }

        var inCurrentRoom = roomId == ChatIds.NormalizeRoomId(_currentRoomId ?? "");
        if (!inCurrentRoom)
        {
            StoreIncomingIfMissing(
                roomId,
                id,
                clientId,
                sender,
                body,
                plain,
                ChatTimestamps.ParseJsonInstant(msg.GetProperty("sent_at")));
        }
        var alreadyShown = inCurrentRoom && _messages.Any(m => SameIncomingMessage(m, id, clientId));
        if (inCurrentRoom && !alreadyShown)
        {
            _messages.Add(new ChatMessage
            {
                Id = id,
                RoomId = roomId,
                SenderUserId = sender,
                ClientMessageId = clientId,
                Body = body,
                PlainText = plain,
                SentAt = ChatTimestamps.ParseJsonInstant(msg.GetProperty("sent_at")),
                IsMine = false,
                DeliveryState = MessageDeliveryState.Pending,
            });
            SetLocalContactPreview(roomId, plain, _messages[^1].SentAt, mine: false);
            RefreshNeighborRows(_messages.Count - 1);
            if (_stickToBottom)
                ScrollMessagesToEnd();
            SchedulePersistCurrentRoomMessages();
        }

        try
        {
            await _ws.MarkDeliveredAsync(roomId, id);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"delivered 표시 실패: {ex.Message}");
        }

        if (IsChatRoomInView(roomId))
        {
            try
            {
                await _ws.MarkReadAsync(roomId, id);
                await _api.MarkReadAsync(roomId, id);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"read 표시 실패: {ex.Message}");
            }

            ZeroUnreadForRoom(roomId);
        }
        else if (firstDelivery)
        {
            BumpUnreadForRoom(roomId);
            ScheduleDebouncedContactsRefresh(scheduleTransferResume: false);
            NotifyIncomingChat(roomId, sender, plain);
        }
    }

    private static bool SameIncomingMessage(ChatMessage message, string? id, string? clientId) =>
        MatchesMessageId(message, id) || MatchesMessageId(message, clientId);

    private static bool MatchesMessageId(ChatMessage message, string? value)
    {
        if (string.IsNullOrEmpty(value))
            return false;
        return string.Equals(message.Id, value, StringComparison.OrdinalIgnoreCase)
               || string.Equals(message.ClientMessageId, value, StringComparison.OrdinalIgnoreCase);
    }

    private void NotifyIncomingChat(string roomId, string senderUserId, string plain)
    {
        var roomContact = FindContactByRoom(roomId);
        if (roomContact?.IsGroup == true)
            ShowIncomingMessageNotification(roomContact.Id, plain, LookupContactLoginId(senderUserId));
        else
            ShowIncomingMessageNotification(senderUserId, plain);
    }

    private void NoteGroupCreated(string roomId, string creatorLoginId)
    {
        var room = ChatIds.NormalizeRoomId(roomId);
        var id = "group-created:" + room;
        var who = string.IsNullOrWhiteSpace(creatorLoginId) ? "A member" : creatorLoginId.Trim();
        var text = $"{who} created the group.";
        var at = DateTime.UtcNow;
        var cached = _offline.LoadRoomMessages(room);
        if (!cached.Any(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase)))
        {
            cached.Add(new ChatMessage
            {
                Id = id,
                RoomId = room,
                Body = text,
                PlainText = text,
                SentAt = at,
            });
            _offline.SaveRoomMessages(room, cached);
        }

        SetLocalContactPreview(room, text, at, mine: false);
        if (!IsUiRoomActive(room) || _messages.Any(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase)))
            return;
        _messages.Add(new ChatMessage
        {
            Id = id,
            RoomId = room,
            Body = text,
            PlainText = text,
            SentAt = at,
        });
        SortMessagesByTime();
        ScheduleRenderMessages();
    }

    private bool MarkIncomingMessageOnce(string? messageId, string? clientMessageId)
    {
        var seen = (!string.IsNullOrEmpty(messageId) && _seenIncomingMessageKeys.Contains(messageId))
                   || (!string.IsNullOrEmpty(clientMessageId) && _seenIncomingMessageKeys.Contains(clientMessageId));
        if (!string.IsNullOrEmpty(messageId))
            _seenIncomingMessageKeys.Add(messageId);
        if (!string.IsNullOrEmpty(clientMessageId))
            _seenIncomingMessageKeys.Add(clientMessageId);
        return !seen;
    }

    private ContactVm? FindContactByRoom(string roomId)
    {
        var norm = ChatIds.NormalizeRoomId(roomId);
        return _contacts.FirstOrDefault(c =>
            !string.IsNullOrEmpty(c.DirectRoomId) && ChatIds.NormalizeRoomId(c.DirectRoomId) == norm);
    }

    private void ApplyServerUnread(ContactVm vm, int serverUnread)
    {
        if (vm.UnreadCount == 0
            && !string.IsNullOrEmpty(vm.DirectRoomId)
            && IsChatRoomInView(vm.DirectRoomId))
            return;
        if (serverUnread < vm.UnreadCount
            && !string.IsNullOrEmpty(vm.DirectRoomId)
            && _unreadHoldUntil.TryGetValue(ChatIds.NormalizeRoomId(vm.DirectRoomId), out var holdUntil)
            && holdUntil > DateTime.UtcNow)
            return;
        vm.UnreadCount = serverUnread;
    }

    private string ResolveServerMessageId(ChatMessage message)
    {
        if (IsServerMessageId(message.Id))
            return message.Id;
        var clientId = string.IsNullOrEmpty(message.ClientMessageId) ? message.Id : message.ClientMessageId;
        if (!string.IsNullOrEmpty(clientId)
            && _serverIdsByClientId.TryGetValue(clientId, out var known)
            && IsServerMessageId(known.ServerId))
            return known.ServerId;
        return message.Id;
    }

    private void StoreIncomingIfMissing(
        string roomId,
        string serverId,
        string? clientId,
        string sender,
        string body,
        string plain,
        DateTime sentAt)
    {
        var cached = _offline.LoadRoomMessages(roomId);
        var existing = cached.FirstOrDefault(m => SameIncomingMessage(m, serverId, clientId));
        if (existing != null)
        {
            if (IsServerMessageId(serverId) && !IsServerMessageId(existing.Id))
            {
                existing.Id = serverId;
                if (string.IsNullOrEmpty(existing.ClientMessageId))
                    existing.ClientMessageId = clientId;
                _offline.SaveRoomMessages(roomId, cached);
            }

            return;
        }

        cached.Add(new ChatMessage
        {
            Id = serverId,
            RoomId = roomId,
            SenderUserId = sender,
            ClientMessageId = clientId,
            Body = body,
            PlainText = plain,
            SentAt = sentAt,
            IsMine = false,
            DeliveryState = MessageDeliveryState.Delivered,
        });
        _offline.SaveRoomMessages(roomId, cached);
    }

    private List<ChatMessage> WithoutOrphanLocalFileCards(List<ChatMessage> rows)
    {
        var drop = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var message in rows)
        {
            if (!string.IsNullOrEmpty(message.Id) && _retiredFileMessageIds.Contains(message.Id))
                drop.Add(message.Id);
            if (!string.IsNullOrEmpty(message.FileTransferId) && _retiredFileMessageIds.Contains(message.FileTransferId))
                drop.Add(message.Id);
            if (!IsOrphanLocalFileCard(message) || IsLiveLocalSend(message))
                continue;
            var twin = rows.Any(other =>
                !ReferenceEquals(other, message)
                && other.IsFileTransfer
                && other.IsMine
                && IsServerMessageId(other.FileTransferId)
                && ChatIds.NormalizeRoomId(other.RoomId ?? "") == ChatIds.NormalizeRoomId(message.RoomId ?? "")
                && string.Equals(other.FileName, message.FileName, StringComparison.OrdinalIgnoreCase)
                && Math.Abs((other.SentAt - message.SentAt).TotalSeconds) <= 8);
            if (twin)
                drop.Add(message.Id);
        }

        return drop.Count == 0 ? rows : rows.Where(m => !drop.Contains(m.Id)).ToList();
    }

    private bool IsLiveLocalSend(ChatMessage message)
    {
        var id = message.FileTransferId;
        return !string.IsNullOrEmpty(id)
               && (_senderFilePaths.ContainsKey(id) || _transferStore.GetSender(id) != null);
    }

    private static bool IsOrphanLocalFileCard(ChatMessage message) =>
        message.IsFileTransfer
        && message.IsMine
        && IsLocalTransferId(message.FileTransferId)
        && message.FileStatus is "pending" or "queued";

    private void ZeroUnreadForRoom(string roomId)
    {
        _unreadHoldUntil.Remove(ChatIds.NormalizeRoomId(roomId));
        var contact = FindContactByRoom(roomId);
        if (contact == null || contact.UnreadCount == 0)
            return;
        contact.UnreadCount = 0;
        UpdateTaskbarBadge();
    }

    private void BumpUnreadForRoom(string roomId)
    {
        var contact = FindContactByRoom(roomId);
        if (contact == null)
            return;
        contact.UnreadCount = Math.Max(1, contact.UnreadCount + 1);
        _unreadHoldUntil[ChatIds.NormalizeRoomId(roomId)] = DateTime.UtcNow.AddSeconds(8);
        UpdateTaskbarBadge();
    }

    private void ShowIncomingMessageNotification(string openId, string plainText, string? title = null)
    {
        var normSender = ChatIds.NormalizeUserId(openId);
        var contact = _contacts.ToArray().FirstOrDefault(c => c.Id.Equals(openId, StringComparison.OrdinalIgnoreCase)
            || ChatIds.NormalizeUserId(c.Id) == normSender);
        var name = title ?? contact?.LoginId ?? normSender;
        TrayApplicationService.Instance.ShowIncomingMessageNotification(
            name,
            NotificationPreview(plainText),
            normSender);
        UpdateTaskbarBadge();
    }

    private static string NotificationPreview(string plain)
    {
        var text = plain.Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (text.Length <= 120)
            return text;
        return text[..117] + "...";
    }

    private void ApplyPeerReceipt(JsonElement ev, MessageDeliveryState state)
    {
        if (!ev.TryGetProperty("user_id", out var userEl))
            return;
        var actorId = ChatIds.NormalizeUserId(userEl.GetString() ?? "");
        if (actorId == ChatIds.NormalizeUserId(_me.id))
            return;
        var messageId = ev.GetProperty("message_id").GetString()!;
        if (state == MessageDeliveryState.Read)
            ApplyPeerReadReceiptUpTo(messageId);
        else
            UpdateDelivery(messageId, state);
    }

    private void ApplyPeerReadReceiptUpTo(string pivotMessageId)
    {
        var pivot = FindMessage(pivotMessageId);
        if (pivot == null)
        {
            UpdateDelivery(pivotMessageId, MessageDeliveryState.Read);
            return;
        }

        var pivotAt = pivot.SentAt;
        var roomId = ChatIds.NormalizeRoomId(pivot.RoomId);
        var changed = false;
        foreach (var m in _messages)
        {
            if (!m.IsMine || ChatIds.NormalizeRoomId(m.RoomId) != roomId || m.SentAt > pivotAt)
                continue;
            if (m.DeliveryState >= MessageDeliveryState.Read)
                continue;
            m.DeliveryState = MessageDeliveryState.Read;
            changed = true;
        }

        if (changed)
            RedrawAfterDeliveryChange();
    }

    private void UpdateDelivery(string messageId, MessageDeliveryState state)
    {
        var m = FindMessage(messageId);
        if (m == null || !m.IsMine)
        {
            if (m == null && state == MessageDeliveryState.Read)
                _pendingReadIds.Add(messageId);
            return;
        }
        if (state <= m.DeliveryState)
            return;
        m.DeliveryState = state;
        RedrawAfterDeliveryChange();
    }

    private ChatMessage? FindMessage(string messageId) =>
        _messages.FirstOrDefault(x =>
            string.Equals(x.Id, messageId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(x.ClientMessageId, messageId, StringComparison.OrdinalIgnoreCase));

    private void RedrawAfterDeliveryChange()
    {
        ScheduleRenderMessages();
    }

    private async Task OnFileTransferEvent(JsonElement transfer)
    {
        var t = TransferJson.Parse(transfer);
        var id = t.Id;
        var senderId = t.SenderUserId;
        var isMine = senderId == ChatIds.NormalizeUserId(_me.id);
        var row = TransferJson.RowForViewer(t, _me.id, isMine);
        var status = ViewerStatus(t, row);
        var fileName = t.FileName;
        var isSnapshot = SnapshotTransferHelper.IsSnapshotFileName(fileName);
        var normRoom = t.RoomId;
        RememberTransferMeta(t);

        var inView = IsChatRoomInView(normRoom);
        if (!isMine && inView)
            await MarkTransferDeliveredIfNeededAsync(id, row);
        if (!isMine && status == "pending" && !inView && row is { Delivered: false } && _notifiedTransfers.Add(id))
        {
            NotifyIncomingFileTransfer(senderId, FileTransferLabels.TitleText(fileName, t.ItemCount, t.IsFolder), isSnapshot);
            if (IsUiRoomActive(normRoom))
                ScheduleDebouncedContactsRefresh(scheduleTransferResume: false);
        }

        if (status is "cancelled" or "paused" or "failed" or "rejected")
            AbortLocalFileTransfer(id);
        if (status is "cancelled" or "rejected")
        {
            if (!isMine)
                DeletePartialReceivedFiles(id);
            CleanupSenderTransfer(id);
            _userCancelledTransfers.Remove(id);
            _transferStore.Remove(id);
        }

        if (IsUiRoomActive(normRoom))
        {
            UpsertFileMessage(transfer);
            ApplyGroupRecipientQueueState(id);
            if (!isMine && status == "pending" && isSnapshot)
            {
                var msg = _messages.FirstOrDefault(m => m.FileTransferId == id);
                if (msg != null && !_recipientSavePaths.ContainsKey(id))
                {
                    var savePath = SnapshotPaths.ReceivedFilePath(id, fileName);
                    await AcceptIncomingFileAsync(msg, savePath);
                }
            }
        }
        else if (!isMine)
        {
            await EnsureRoomSubscribedAsync(normRoom);
            if (status == "pending" && isSnapshot)
                await AcceptIncomingFileTransferCoreAsync(normRoom, id, fileName, true);
            else if (status is "accepted" or "in_progress" && isSnapshot)
            {
                _recipientSavePaths[id] = SnapshotPaths.ReceivedFilePath(id, fileName);
                await RequestFilePunchBothAsync(normRoom, id);
                SchedulePunchWatch(id, normRoom);
            }

            else if (status is "accepted" or "in_progress")
                await EnsureIncomingBundleReceivingAsync(id, normRoom);

            ScheduleDebouncedContactsRefresh(scheduleTransferResume: false);
        }

        if (isMine && status == "accepted")
            await StartSenderTransferAsync(id, fileName);
        else if (!isMine && !isSnapshot && status == "accepted" && IsUiRoomActive(normRoom))
            await EnsureIncomingBundleReceivingAsync(id, normRoom);
        if (isMine && status is "cancelled" or "rejected")
            CleanupSenderTransfer(id);
        else if (isMine && status is "completed" or "failed")
        {
            if (!_groupSend.IsGroupTransfer(id) || _groupSend.AllRecipientsCompleted(id))
                CleanupSenderTransfer(id);
        }

        if (isMine && _groupSend.IsGroupTransfer(id))
        {
            var sent = _messages.FirstOrDefault(m => m.FileTransferId == id);
            if (sent != null
                && (sent.FileStatus is not ("pending" or "queued") || _groupSend.AllRecipientsCompleted(id)))
                ApplySenderGroupSendUi(sent, id);
        }
    }

    private void ApplyGroupRecipientQueueState(string transferId)
    {
        // Members receive together, so a later member is not put back to waiting.
    }

    /// <summary>
    /// The sender draws a card with a local id, then the server answers with a different id.
    /// Keep that first card instead of adding a second one.
    /// </summary>
    private void AdoptLocalSenderCard(RoomFileTransfer t)
    {
        if (IsLocalTransferId(t.Id))
            return;
        if (t.SenderUserId != ChatIds.NormalizeUserId(_me.id))
            return;
        var room = ChatIds.NormalizeRoomId(t.RoomId);
        var localPending = _messages.Where(m =>
            m.IsMine
            && m.IsFileTransfer
            && IsLocalTransferId(m.FileTransferId)
            && ChatIds.NormalizeRoomId(m.RoomId ?? "") == room).ToList();
        var named = localPending
            .Where(m => string.Equals(m.FileName, t.FileName, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var match = named.Count == 1 ? named[0] : localPending.Count == 1 ? localPending[0] : null;
        if (string.IsNullOrEmpty(match?.FileTransferId))
            return;
        RetargetSenderTransfer(match.FileTransferId, t.Id);
    }

    private void UpsertFileMessage(
        JsonElement transfer,
        string? statusOverride = null,
        string? localImagePath = null,
        string? fallbackRoomId = null,
        bool render = true)
    {
        var t = TransferJson.Parse(transfer, fallbackRoomId ?? _currentRoomId);
        if (string.IsNullOrEmpty(t.Id))
            return;
        AdoptLocalSenderCard(t);
        RememberTransferMeta(t);
        var transferId = t.Id;
        var isMine = t.SenderUserId == ChatIds.NormalizeUserId(_me.id);
        var row = TransferJson.RowForViewer(t, _me.id, isMine);
        var status = statusOverride ?? ViewerStatus(t, row);
        if (isMine && _groupSend.IsGroupTransfer(transferId))
        {
            if (_groupSend.AllRecipientsCompleted(transferId))
                status = "completed";
            else if (status is "completed" or "failed")
                status = "in_progress";
        }
        if (status == "expired")
            status = "pending";
        var isSnapshot = SnapshotTransferHelper.IsSnapshotFileName(t.FileName);

        if (!string.IsNullOrEmpty(localImagePath) && File.Exists(localImagePath))
            _transferLocalPaths[transferId] = localImagePath;
        else if (status == "completed" || isMine)
            localImagePath = ResolveStoredImagePath(transferId, t.FileName, status);
        else
            localImagePath = null;
        status = FileTransferViewStatus.WithLocalFileOverride(status, isSnapshot ? localImagePath : null);

        var existing = _messages.FirstOrDefault(m => m.IsFileTransfer && m.FileTransferId == transferId);
        var created = existing == null;
        if (existing == null)
        {
            existing = new ChatMessage
            {
                Id = $"file:{transferId}",
                SentAt = t.CreatedAt ?? ChatTimestamps.NormalizeUtc(DateTime.UtcNow),
                IsFileTransfer = true,
                FileTransferId = transferId,
                FileStatus = status,
            };
            _messages.Add(existing);
            if (isMine && statusOverride == "pending")
                _forceScrollToEnd = true;
        }
        else
            existing.FileStatus = MergeFileTransferStatus(existing.FileStatus, status);

        existing.RoomId = t.RoomId;
        existing.SenderUserId = t.SenderUserId;
        existing.IsMine = isMine;
        existing.FileName = t.FileName;
        existing.FileSizeBytes = t.FileSizeBytes;
        existing.MimeType = t.MimeType;
        existing.IsSnapshot = isSnapshot;
        existing.Caption = t.Caption;
        existing.ItemCount = t.ItemCount;
        existing.IsFolder = t.IsFolder;
        existing.Items = t.Items;
        existing.RecipientUserIds = t.Recipients.Select(r => r.UserId).ToList();
        existing.PeerDelivered = t.Recipients.Any(r => r.Delivered);
        existing.FailureReason = row?.FailureReason;
        if (row != null && row.BytesDone > existing.BytesDone)
            existing.BytesDone = row.BytesDone;
        if (existing.FileStatus == "paused" && existing.FileSizeBytes > 0)
            existing.FilePercent = existing.BytesDone * 100.0 / existing.FileSizeBytes;
        if (!string.IsNullOrEmpty(localImagePath))
            existing.LocalImagePath = localImagePath;

        SortMessagesByTime();
        if (created && !string.IsNullOrEmpty(existing.RoomId))
        {
            var normRoom = ChatIds.NormalizeRoomId(existing.RoomId);
            var contact = _contacts.FirstOrDefault(c =>
                !string.IsNullOrEmpty(c.DirectRoomId) && ChatIds.NormalizeRoomId(c.DirectRoomId) == normRoom);
            if (contact == null || contact.PreviewAt is not { } prev || existing.SentAt >= prev)
            {
                var label = isSnapshot ? "📷 Snapshot" : FileTransferLabels.Title(existing);
                SetLocalContactPreview(existing.RoomId, label, existing.SentAt, isMine);
            }
        }
        if (render)
        {
            RenderMessages();
            PersistCurrentRoomMessages();
        }

        if (IsTerminalFileStatus(existing.FileStatus))
            HideFileProgressOverlay();
    }

    private static string MergeFileTransferStatus(string current, string incoming)
    {
        if (IsTerminalFileStatus(current) && IsStaleFileStatusDowngrade(current, incoming))
            return current;
        return incoming;
    }

    private static bool IsTerminalFileStatus(string status) =>
        status is "completed" or "failed" or "rejected" or "cancelled";

    private static bool IsStaleFileStatusDowngrade(string current, string incoming) =>
        incoming is "pending" or "accepted" or "in_progress";

    private async Task StartSenderTransferAsync(string transferId, string? fileName)
    {
        var punchRoom = TransferRoomId(transferId);
        if (string.IsNullOrEmpty(punchRoom))
            return;

        if (_groupSend.IsGroupTransfer(transferId) && !_groupSend.AnyPending(transferId))
            return;

        string? punchTarget = null;

        var bundle = ResolveSenderBundle(transferId, fileName);
        if (bundle == null)
        {
            if (punchTarget != null)
                _groupSend.EndSession(transferId, success: false);
            return;
        }

        var (paths, sizes) = bundle.Value;
        var problem = FileTransferTcpService.CheckSources(paths, sizes);
        if (problem != null)
        {
            if (punchTarget != null)
                _groupSend.EndSession(transferId, success: false);
            await ReportSourceMissingAsync(transferId, problem);
            return;
        }

        if (!_senderTransferStarted.Add(transferId))
        {
            if (_senderListenEndpoints.TryGetValue(transferId, out var open))
            {
                if (_groupSend.IsGroupTransfer(transferId))
                    await PunchGroupRecipientsAsync(punchRoom, transferId, open.Host, open.Port);
                else
                    await SendFilePunchUnicastAsync(punchRoom, transferId, open.Host, open.Port, punchTarget);
            }

            return;
        }

        var port = Random.Shared.Next(52000, 58000);
        var host = FileTransferTcpService.PickLanAddress();
        _senderListenEndpoints[transferId] = (host, port);
        var fileMsg = _messages.FirstOrDefault(m => m.FileTransferId == transferId);
        var displayName = fileMsg != null ? FileTransferLabels.TitleText(fileMsg) : fileName ?? "file";

        var sendCts = new CancellationTokenSource();
        _senderTransferCts[transferId] = sendCts;
        var capturedTarget = punchTarget;
        var capturedFileName = fileName;
        _ = Task.Run(async () =>
        {
            var sessionOk = false;
            try
            {
                if (_groupSend.IsGroupTransfer(transferId))
                    await _fileTcp.SendToEachAsync(paths, sizes, port, transferId, displayName, sendCts.Token);
                else
                    await _fileTcp.SendBundleAsync(paths, sizes, port, transferId, displayName, sendCts.Token);
                sessionOk = true;
                await Dispatcher.InvokeAsync(() =>
                {
                    if (_userCancelledTransfers.Contains(transferId))
                        return;
                    ApplySenderAfterSession(transferId, paths);
                });
            }
            catch (OperationCanceledException)
            {
                await Dispatcher.InvokeAsync(() =>
                {
                    var m = _messages.FirstOrDefault(x => x.FileTransferId == transferId);
                    if (m != null && _userCancelledTransfers.Contains(transferId))
                    {
                        m.FileStatus = "cancelled";
                        HideFileProgressOverlay();
                        RenderMessages();
                    }
                });
            }
            catch (TransferSourceMissingException ex)
            {
                await Dispatcher.InvokeAsync(() => ReportSourceMissingAsync(transferId, ex.Reason)).Task.Unwrap();
            }
            catch (Exception ex)
            {
                AppLog.Warn($"파일 TCP 전송 중단 ({transferId}): {ex.Message}");
            }
            finally
            {
                await Dispatcher.InvokeAsync(async () =>
                {
                    if (_groupSend.IsGroupTransfer(transferId))
                        _groupSend.EndSession(transferId, sessionOk);

                    if (_senderTransferCts.TryGetValue(transferId, out var current) && current == sendCts)
                        _senderTransferCts.Remove(transferId);
                    _senderTransferStarted.Remove(transferId);
                    _senderListenEndpoints.Remove(transferId);

                    if (_groupSend.IsGroupTransfer(transferId)
                        && !_userCancelledTransfers.Contains(transferId)
                        && _groupSend.AnyPending(transferId))
                        await StartSenderTransferAsync(transferId, capturedFileName);
                });
                sendCts.Dispose();
            }
        });

        await Task.Delay(80);
        if (_groupSend.IsGroupTransfer(transferId))
            await PunchGroupRecipientsAsync(punchRoom, transferId, host, port);
        else
            await SendFilePunchUnicastAsync(punchRoom, transferId, host, port, capturedTarget);
    }

    private async Task PunchGroupRecipientsAsync(string room, string transferId, string host, int port)
    {
        var targets = _groupSend.PendingRecipientIds(transferId);
        if (targets.Count == 0)
            targets = _transferRecipients.GetValueOrDefault(transferId) ?? RecipientsForRoom(room);
        foreach (var userId in targets.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(userId))
                continue;
            await SendFilePunchUnicastAsync(room, transferId, host, port, userId);
        }
    }

    private void ApplySenderAfterSession(string transferId, IReadOnlyList<string> paths)
    {
        var m = _messages.FirstOrDefault(x => x.FileTransferId == transferId);
        if (m == null)
            return;

        if (_groupSend.IsGroupTransfer(transferId))
        {
            ApplySenderGroupSendUi(m, transferId);
            HideFileProgressOverlay();
            RenderMessages();
            return;
        }

        m.FilePercent = 100;
        m.BytesDone = m.FileSizeBytes;
        if (m.FileStatus is not ("completed" or "cancelled" or "failed" or "rejected" or "paused"))
            m.FileStatus = "in_progress";
        if (m.IsImageTransfer && paths.Count == 1 && File.Exists(paths[0]))
        {
            if (m.IsSnapshot)
            {
                var persisted = SnapshotPaths.TryPersistTransferFile(transferId, m.FileName, paths[0]);
                m.LocalImagePath = persisted ?? paths[0];
                if (persisted != null)
                    _transferLocalPaths[transferId] = persisted;
            }
            else
                m.LocalImagePath = paths[0];
        }

        HideFileProgressOverlay();
        RenderMessages();
    }

    private void ApplySenderGroupSendUi(ChatMessage m, string transferId)
    {
        if (_groupSend.AllRecipientsCompleted(transferId))
        {
            m.FileStatus = "completed";
            m.FilePercent = 100;
            m.BytesDone = m.FileSizeBytes;
            return;
        }

        m.FileStatus = "in_progress";
        var progress = _groupSend.Progress(transferId);
        if (progress is { Total: > 0 } p)
            m.FilePercent = 100.0 * p.Done / p.Total;
    }

    private async Task SendFilePunchUnicastAsync(
        string punchRoom,
        string transferId,
        string host,
        int port,
        string? targetUserId)
    {
        var punched = await _ws.SendFilePunchAsync(punchRoom, transferId, host, port, targetUserId);
        if (!punched)
            AppLog.Warn($"file_punch Send failed (transfer={transferId})");
        if (_lan == null)
            return;

        if (!string.IsNullOrEmpty(targetUserId))
        {
            await _lan.SendToUsersAsync(
                [targetUserId],
                new LanEnvelope
                {
                    Type = "file_punch",
                    RoomId = punchRoom,
                    SenderUserId = _me.id,
                    TransferId = transferId,
                    Host = host,
                    Port = port,
                    TargetUserId = targetUserId,
                },
                FallbackLanIp(targetUserId));
            return;
        }

        var recipients = RecipientsForRoom(punchRoom);
        await _lan.SendToUsersAsync(
            recipients,
            new LanEnvelope
            {
                Type = "file_punch",
                RoomId = punchRoom,
                SenderUserId = _me.id,
                TransferId = transferId,
                Host = host,
                Port = port,
            },
            recipients.Count == 1 ? FallbackLanIp(recipients[0]) : null);
    }

    private async Task ReportSourceMissingAsync(string transferId, string reason)
    {
        var m = _messages.FirstOrDefault(x => x.FileTransferId == transferId);
        if (m != null)
        {
            m.FileStatus = "failed";
            m.FailureReason = reason;
            RenderMessages();
        }

        foreach (var recipient in _transferRecipients.GetValueOrDefault(transferId) ?? [])
        {
            try
            {
                await _api.ReportFileTransferFailureAsync(transferId, recipient, reason);
            }
            catch (Exception ex)
            {
                AppLog.Warn($"파일 없음 보고 실패 ({transferId}): {ex.Message}");
            }
        }
    }

    private void CleanupSenderTransfer(string transferId)
    {
        PersistSentSnapshotIfNeeded(transferId);
        _senderFilePaths.Remove(transferId);
        _senderTransferStarted.Remove(transferId);
        _senderListenEndpoints.Remove(transferId);
        if (_ephemeralSendPayloads.Remove(transferId, out var payload))
            payload.Dispose();
        if (_folderSnapshotRoots.Remove(transferId, out var snapshotRoot))
            FolderSendSnapshot.Delete(snapshotRoot);
    }

    private void PersistSentSnapshotIfNeeded(string transferId)
    {
        var msg = _messages.FirstOrDefault(m => m.FileTransferId == transferId);
        if (msg == null || !msg.IsSnapshot)
            return;

        string? src = null;
        if (_senderFilePaths.TryGetValue(transferId, out var senderPath) && File.Exists(senderPath))
            src = senderPath;
        else if (!string.IsNullOrEmpty(msg.LocalImagePath) && File.Exists(msg.LocalImagePath))
            src = msg.LocalImagePath;

        if (src == null)
            return;

        var dest = SnapshotPaths.TryPersistTransferFile(transferId, msg.FileName, src);
        if (dest == null)
            return;
        _transferLocalPaths[transferId] = dest;
        msg.LocalImagePath = dest;
    }

    private Task OnFilePunch(JsonElement ev) =>
        _fileReceiveCoordinator.RunExclusiveAsync(() => OnFilePunchCoreAsync(ev));

    private async Task OnFilePunchCoreAsync(JsonElement ev)
    {
        var host = ev.GetProperty("host").GetString()!;
        var port = ev.GetProperty("port").GetInt32();
        var transferId = ev.GetProperty("transfer_id").GetString()!;
        if (_recipientReceiveCts.ContainsKey(transferId))
            return;

        if (ev.TryGetProperty("target_user_id", out var targetEl)
            && targetEl.ValueKind == JsonValueKind.String)
        {
            var target = targetEl.GetString();
            if (!string.IsNullOrEmpty(target)
                && ChatIds.NormalizeUserId(target) != ChatIds.NormalizeUserId(_me.id))
            {
                var waiting = _messages.FirstOrDefault(m => m.FileTransferId == transferId);
                if (waiting != null && !waiting.IsMine
                    && waiting.FileStatus is "accepted" or "pending" or "queued")
                {
                    waiting.FileStatus = "queued";
                    RenderMessages();
                }

                return;
            }
        }

        List<string> targets;
        List<long> sizes;
        var receiver = _transferStore.GetReceiver(transferId);
        if (receiver != null && receiver.TargetPaths.Count > 0 && receiver.TargetPaths.Count == receiver.Sizes.Count)
        {
            targets = receiver.TargetPaths;
            sizes = receiver.Sizes;
        }
        else if (_recipientSavePaths.TryGetValue(transferId, out var savePath)
                 && !Directory.Exists(savePath)
                 && _transferSizes.GetValueOrDefault(transferId) > 0)
        {
            targets = [savePath];
            sizes = [_transferSizes.GetValueOrDefault(transferId)];
        }
        else
        {
            _pendingFilePunches[transferId] = ev.Clone();
            return;
        }

        var fileMsg = _messages.FirstOrDefault(m => m.FileTransferId == transferId);
        var knownStatus = fileMsg?.FileStatus ?? _transferViewerStatus.GetValueOrDefault(transferId);
        if (knownStatus is "completed" or "cancelled" or "failed" or "paused" or "rejected")
            return;
        if (fileMsg != null)
        {
            fileMsg.FileStatus = "in_progress";
            RenderMessages();
        }

        var displayName = fileMsg != null ? FileTransferLabels.TitleText(fileMsg) : Path.GetFileName(targets[0]);
        var receiveCts = new CancellationTokenSource();
        _recipientReceiveCts[transferId] = receiveCts;
        try
        {
            await _fileTcp.ReceiveBundleAsync(host, port, targets, sizes, transferId, displayName, receiveCts.Token);
            await _api.RecipientCompleteAsync(transferId, true);
            if (targets.Count == 1)
                _transferLocalPaths[transferId] = targets[0];
            _recipientSavePaths.Remove(transferId);
            _pendingFilePunches.Remove(transferId);
            fileMsg = _messages.FirstOrDefault(m => m.FileTransferId == transferId);
            if (fileMsg != null)
            {
                fileMsg.FileStatus = "completed";
                fileMsg.FilePercent = 100;
                fileMsg.BytesDone = fileMsg.FileSizeBytes;
                if (targets.Count == 1)
                    fileMsg.LocalImagePath = targets[0];
                HideFileProgressOverlay();
                RenderMessages();
            }
        }
        catch (OperationCanceledException)
        {
            if (fileMsg != null && _userCancelledTransfers.Contains(transferId))
            {
                fileMsg.FileStatus = "cancelled";
                HideFileProgressOverlay();
                RenderMessages();
            }
        }
        catch (TransferSourceMissingException ex)
        {
            if (fileMsg != null)
            {
                fileMsg.FileStatus = "failed";
                fileMsg.FailureReason = ex.Reason;
                HideFileProgressOverlay();
                RenderMessages();
            }
        }
        catch (TransferLocalWriteException ex)
        {
            AppLog.Warn($"파일 저장 실패 ({transferId}): {ex.Message}");
            try
            {
                await _api.RecipientCompleteAsync(transferId, false, ex.Message);
            }
            catch (Exception apiEx)
            {
                AppLog.Warn($"파일 실패 보고 실패 ({transferId}): {apiEx.Message}");
            }

            if (fileMsg != null)
            {
                fileMsg.FileStatus = "failed";
                RenderMessages();
            }
        }
        catch (Exception ex)
        {
            AppLog.Warn($"파일 수신 중단 ({transferId}): {ex.Message}");
            if (fileMsg != null && !fileMsg.IsMine)
            {
                var keepQueued = _groupSend.IsGroupTransfer(transferId)
                                 && ex is TimeoutException or IOException;
                fileMsg.FileStatus = keepQueued ? "queued" : "accepted";
                if (keepQueued)
                    fileMsg.FailureReason = null;
                RenderMessages();
            }

            if (!_userCancelledTransfers.Contains(transferId))
                SchedulePunchWatch(transferId, TransferRoomId(transferId));
        }
        finally
        {
            if (_recipientReceiveCts.TryGetValue(transferId, out var current) && current == receiveCts)
                _recipientReceiveCts.Remove(transferId);
            receiveCts.Dispose();
        }
    }

    private sealed class ContactVm : INotifyPropertyChanged
    {
        private int _unreadCount;
        private bool _online;
        private string? _lanIp;
        private string _loginId = "";
        private string? _preview;
        private DateTime? _previewAt;
        private bool _previewMine;

        public string Id { get; set; } = "";
        public bool IsGroup { get; init; }
        public bool CanDeleteGroup { get; set; }
        public Visibility PersonMarkVisibility => IsGroup ? Visibility.Collapsed : Visibility.Visible;
        public Visibility GroupMarkVisibility => IsGroup ? Visibility.Visible : Visibility.Collapsed;

        public string LoginId
        {
            get => _loginId;
            set
            {
                if (_loginId == value) return;
                _loginId = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(Initial));
            }
        }

        public bool Online
        {
            get => _online;
            set
            {
                if (_online == value) return;
                _online = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(OnlineDotVisibility));
                OnPropertyChanged(nameof(PresenceText));
                OnPropertyChanged(nameof(SubtitleText));
                OnPropertyChanged(nameof(LanIpLabel));
                OnPropertyChanged(nameof(LanIpVisibility));
            }
        }

        public string? LanIp
        {
            get => _lanIp;
            set
            {
                if (_lanIp == value) return;
                _lanIp = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(LanIpLabel));
                OnPropertyChanged(nameof(LanIpVisibility));
            }
        }

        public string PresenceText => IsGroup ? "Group" : ContactPresenceFormatter.Format(Online);
        public string LanIpLabel =>
            !IsGroup && Online && !string.IsNullOrWhiteSpace(LanIp) ? $"  ·  {LanIp}" : "";
        public Visibility LanIpVisibility =>
            LanIpLabel.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        public string Initial => AvatarPalette.Initial(LoginId);
        public Brush AvatarBrush => AvatarPalette.For(Id);
        public Visibility OnlineDotVisibility => !IsGroup && Online ? Visibility.Visible : Visibility.Collapsed;

        public string SubtitleText =>
            string.IsNullOrEmpty(_preview) ? PresenceText : _previewMine ? $"You: {_preview}" : _preview;

        public DateTime? PreviewAt => _previewAt;
        public string PreviewTime => _previewAt is { } at ? ChatTimestamps.FormatListTime(at) : "";

        public void SetPreview(string? text, DateTime? at, bool mine)
        {
            if (_preview == text && _previewAt == at && _previewMine == mine) return;
            _preview = text;
            _previewAt = at;
            _previewMine = mine;
            OnPropertyChanged(nameof(SubtitleText));
            OnPropertyChanged(nameof(PreviewTime));
        }

        public void ApplyServerPreview(string? text, DateTime? at, bool mine)
        {
            if (_previewAt is { } local && (at == null || at <= local))
                return;
            SetPreview(text, at, mine);
        }

        public string? DirectRoomId { get; set; }

        public int UnreadCount
        {
            get => _unreadCount;
            set
            {
                if (_unreadCount == value) return;
                _unreadCount = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(BadgeVisibility));
                OnPropertyChanged(nameof(UnreadBadgeText));
            }
        }

        public string UnreadBadgeText => UnreadCount > 99 ? "99+" : UnreadCount.ToString();
        public Visibility BadgeVisibility => UnreadCount > 0 ? Visibility.Visible : Visibility.Collapsed;

        public event PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

        public static ContactVm ForGroup(RoomItem room)
        {
            var roomId = ChatIds.NormalizeRoomId(room.Id);
            var vm = new ContactVm
            {
                Id = "group:" + roomId,
                IsGroup = true,
                DirectRoomId = roomId,
            };
            vm.LoginId = string.IsNullOrWhiteSpace(room.Name) ? "Group" : room.Name.Trim();
            vm.UnreadCount = room.UnreadCount;
            vm.ApplyServerPreview(room.LastMessagePreview, room.LastMessageAt, room.LastMessageMine);
            return vm;
        }

        public static ContactVm From(ContactItem c)
        {
            var vm = new ContactVm { Id = c.Id };
            vm.ApplyFrom(c);
            vm.UnreadCount = c.UnreadCount;
            return vm;
        }

        public void ApplyFrom(ContactItem c)
        {
            LoginId = c.LoginId;
            Online = c.Online;
            LanIp = c.Online ? c.LanIp : null;
            if (!string.IsNullOrEmpty(c.DirectRoomId))
                DirectRoomId = c.DirectRoomId;
            ApplyServerPreview(c.LastMessagePreview, c.LastMessageAt, c.LastMessageMine);
        }
    }
}
