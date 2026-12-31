using System.Collections.ObjectModel;
using System.ComponentModel;
#if VPET_AVALONIA
using Avalonia;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DataGridSortingEventArgs = Avalonia.Controls.DataGridColumnEventArgs;
using Brush = Avalonia.Media.IBrush;
using FrameworkElement = Avalonia.Controls.Control;
using MouseButtonEventArgs = Avalonia.Input.TappedEventArgs;
using TemperatureChangedEventArgs = Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs;
#else
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TemperatureChangedEventArgs = System.Windows.RoutedPropertyChangedEventArgs<double>;
#endif
using VPetLLM.Core.Routing;
using VPetLLM.UI.Windows;
using VPetLLM.Utils.Data;
using VPetLLM.Utils.Localization;
using PluginManager = VPetLLM.Utils.Plugin.PluginManager;

namespace VPetLLM.UI.Controls
{
    /// <summary>
    /// 统一渠道管理：一张跨类型的渠道表（排序、筛选、就地改优先级/权重、测试、启停），
    /// 点编辑进入二级页面改单个渠道。编辑在副本上进行，保存才写回。
    /// </summary>
    public partial class ChannelManagerView : UserControl
    {
        private Setting? _settings;
        private Func<RoutedChatCore?>? _coreProvider;
        private Action? _onChanged;

        private readonly ObservableCollection<ChannelRow> _rows = new();
        private readonly FreeQuotaDisplay _freeQuota;
#if VPET_AVALONIA
        private DataGridCollectionView? _view;
        private string? _sortPath;
        private ListSortDirection _sortDirection;
        private DataGridColumn Col_Name => Grid_Channels.Columns[1];
        private DataGridColumn Col_Type => Grid_Channels.Columns[2];
        private DataGridColumn Col_Status => Grid_Channels.Columns[3];
        private DataGridColumn Col_Mode => Grid_Channels.Columns[4];
        private DataGridColumn Col_Priority => Grid_Channels.Columns[5];
        private DataGridColumn Col_Weight => Grid_Channels.Columns[6];
        private DataGridColumn Col_Usage => Grid_Channels.Columns[7];
        private DataGridColumn Col_Latency => Grid_Channels.Columns[8];
        private DataGridColumn Col_LastTest => Grid_Channels.Columns[9];
        private DataGridColumn Col_Actions => Grid_Channels.Columns[10];
#else
        private ListCollectionView? _view;
#endif
        private DispatcherTimer? _clock;
        private bool _subscribed;

        // MOD 启停/更新后刷新用途注册表用的防抖计时器：LoadPlugins 连着装 N 个插件、
        // UpdatePlugin 卸了又装，短时间内会连发多次事件，合并成一次刷新
        private DispatcherTimer? _pluginsRefreshTimer;
        private Action? _onPluginsChanged;

        // ── 编辑页状态 ──
        private Setting.ChannelNodeBase? _original; // 编辑中的原节点；新增时为 null
        private Setting.ChannelNodeBase? _draft;
        private bool _loadingForm;
        private CancellationTokenSource? _modelFetchCts;
        private ApiPresetData? _presets;

        private static readonly Setting.ChannelKind[] AllKinds =
        {
            Setting.ChannelKind.OpenAIChat,
            Setting.ChannelKind.OpenAIResponses,
            Setting.ChannelKind.Gemini,
            Setting.ChannelKind.Ollama,
            Setting.ChannelKind.LMStudio,
            Setting.ChannelKind.Free,
            Setting.ChannelKind.ChatVPet,
        };

        public ChannelManagerView()
        {
            InitializeComponent();
            _freeQuota = new FreeQuotaDisplay(this, () => Lang, Text_FreeQuota, Ed_FreeQuota);
            // 不在 XAML 根元素上挂事件：生成代码会写成 VPetLLM.UI...，被同名主类 VPetLLM.VPetLLM 截胡
            Loaded += (_, _) => Subscribe();
            Unloaded += UserControl_Unloaded;
        }

        private string Lang => _settings?.Language ?? "zh-hans";

        private string T(string key, string fallback) => LanguageHelper.Get("Channels." + key, Lang, fallback);

        /// <summary>
        /// 挂到设置上。<paramref name="onChanged"/> 在任何会改动设置的操作后调用（由窗口负责落盘）。
        /// </summary>
        public void Attach(Setting settings, Func<RoutedChatCore?> coreProvider, Action onChanged)
        {
            _settings = settings;
            _coreProvider = coreProvider;
            _onChanged = onChanged;

            if (_view is null)
            {
#if VPET_AVALONIA
                _view = new DataGridCollectionView(_rows);
#else
                _view = (ListCollectionView)CollectionViewSource.GetDefaultView(_rows);
#endif
                _view.Filter = FilterRow;
                Grid_Channels.ItemsSource = _view;
                ApplySort(Col_Priority, "Priority", ListSortDirection.Descending);
            }

            CheckBox_Failover.IsChecked = settings.EnableFallback;
            RefreshLanguage();
            ReloadRows();
            Subscribe();
            ShowList();
        }

        private void Quota_Click(object sender, RoutedEventArgs e)
        {
            if (_settings != null) winChannelQuota.Open(OwnerWindow(), _settings, _coreProvider?.Invoke(),
                (Grid_Channels.SelectedItem as ChannelRow)?.Node);
        }

        private Window? OwnerWindow()
        {
#if VPET_AVALONIA
            return TopLevel.GetTopLevel(this) as Window;
#else
            return Window.GetWindow(this);
#endif
        }

        private Brush SecondaryTextBrush()
        {
#if VPET_AVALONIA
            return this.TryFindResource("SecondaryTextBrush", out var value) && value is Brush brush
                ? brush
                : Brushes.Gray;
#else
            return (Brush)FindResource("SecondaryTextBrush");
#endif
        }

        private void PostToUi(Action action)
        {
#if VPET_AVALONIA
            Dispatcher.UIThread.Post(action);
#else
            Dispatcher.BeginInvoke(action);
#endif
        }

        private void PostToUi(Action action, DispatcherPriority priority)
        {
#if VPET_AVALONIA
            Dispatcher.UIThread.Post(action, priority);
#else
            Dispatcher.BeginInvoke(action, priority);
#endif
        }

        private static bool ViewIsVisible(FrameworkElement control)
        {
#if VPET_AVALONIA
            return control.IsVisible;
#else
            return control.Visibility == Visibility.Visible;
#endif
        }

        private static void SetViewVisible(FrameworkElement control, bool visible)
        {
#if VPET_AVALONIA
            control.IsVisible = visible;
#else
            control.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
#endif
        }

        private void Subscribe()
        {
            if (_subscribed || _settings is null) return;
            ChannelStatsRecorder.Changed += OnStatsChanged;
            _onPluginsChanged = () => PostToUi(QueuePluginsRefresh);
            PluginManager.PluginsChanged += _onPluginsChanged;
            _clock ??= new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            _clock.Tick += Clock_Tick;
            _clock.Start();
            _subscribed = true;
        }

        private void UserControl_Unloaded(object sender, RoutedEventArgs e)
        {
            // 统计事件挂在静态类上，不摘掉就会把整个设置窗口留在内存里
            if (!_subscribed) return;
            ChannelStatsRecorder.Changed -= OnStatsChanged;
            PluginManager.PluginsChanged -= _onPluginsChanged;
            if (_clock is not null)
            {
                _clock.Tick -= Clock_Tick;
                _clock.Stop();
            }
            _subscribed = false;
        }

        private void Clock_Tick(object? sender, EventArgs e)
        {
            foreach (var row in _rows) row.RefreshAll();
        }

        private void OnStatsChanged(Setting.ChannelNodeBase node)
        {
            PostToUi(() =>
            {
                _rows.FirstOrDefault(r => ReferenceEquals(r.Node, node))?.RefreshAll();
            });
        }

        // ═══════════════════════ MOD 生命周期刷新 ═══════════════════════

        /// <summary>MOD 启停/更新后短窗内多次触发 → 200ms 防抖合并成一次刷新。</summary>
        private void QueuePluginsRefresh()
        {
            _pluginsRefreshTimer ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            _pluginsRefreshTimer.Tick -= OnPluginsRefreshTick;
            _pluginsRefreshTimer.Tick += OnPluginsRefreshTick;
            _pluginsRefreshTimer.Stop();
            _pluginsRefreshTimer.Start();
        }

        private void OnPluginsRefreshTick(object? sender, EventArgs e)
        {
            _pluginsRefreshTimer?.Stop();
            RefreshForPluginsChanged();
        }

        /// <summary>
        /// 插件集合/启停状态变了：列表页行徽标重算（ModeText 从注册表现算），
        /// 编辑页只重建用途复选框——整个 LoadForm 会冲掉用户正在填、还没保存的内容。
        /// </summary>
        private void RefreshForPluginsChanged()
        {
            ReloadRows();
            if (_draft is not null and not Setting.ChatVPetNodeSetting && ViewIsVisible(Page_Editor))
                RefreshPurposeChecks(Setting.GetNodePurposes(_draft));
        }

        // ═══════════════════════ 列表 ═══════════════════════

        public void ReloadRows()
        {
            if (_settings is null) return;

            var selected = (Grid_Channels.SelectedItem as ChannelRow)?.Node;
            foreach (var row in _rows) row.RoutingEdited -= Row_RoutingEdited;
            _rows.Clear();

            _settings.EnsureChannelIds();
            foreach (var node in _settings.EnumerateChannels())
            {
                var row = new ChannelRow(node, T);
                row.RoutingEdited += Row_RoutingEdited;
                _rows.Add(row);
            }

            if (selected is not null)
                Grid_Channels.SelectedItem = _rows.FirstOrDefault(r => ReferenceEquals(r.Node, selected));

            UpdateSummary();
        }

        private void UpdateSummary()
        {
            if (_settings is null) return;

            var all = _settings.EnumerateChannels();
            var enabled = all.Where(c => c.CanRoute).ToList();
            var primary = enabled
                .OrderByDescending(c => c.Priority)
                .ThenByDescending(c => c.Weight)
                .ThenBy(c => c.Id)
                .FirstOrDefault();

            var text = string.Format(T("Summary", "共 {0} 个渠道，已启用 {1} 个。"), all.Count, enabled.Count);
            if (primary is not null)
            {
                var tier = enabled.Count(c => c.Priority == primary.Priority);
                text += " " + (tier > 1
                    ? string.Format(T("Summary.Tier", "当前首选层：优先级 {0}，{1} 个渠道按权重分担。"), primary.Priority, tier)
                    : string.Format(T("Summary.Primary", "当前首选：#{0} {1}（优先级 {2}）。"), primary.Id, primary.Name, primary.Priority));
            }
            else if (all.Count > 0)
            {
                text += " " + T("Summary.NoneEnabled", "没有启用的渠道，对话将无法进行。");
            }
#if VPET_AVALONIA
            if (all.Any(c => c is Setting.ChatVPetNodeSetting { UsePlugin: true }))
                text += " " + UnsupportedChatVPetMessage;
#endif
            if (enabled.Any(c => c is Setting.ChatVPetNodeSetting))
                text += " " + T("ChatVPet.NoFallback", "ChatVPet 请求失败后不会自动切换渠道。");
            Text_Summary.Text = text;
            SetViewVisible(Text_FreeQuota, all.Any(c => c is Setting.FreeNodeSetting));

            var anyVisible = _view is not null && !_view.IsEmpty;
            SetViewVisible(Panel_Empty, !(anyVisible));
            Text_Empty.Text = _rows.Count == 0
                ? T("Empty", "还没有渠道，点「添加渠道」开始。")
                : T("EmptyFiltered", "没有符合筛选条件的渠道");
        }

        private void Row_RoutingEdited(ChannelRow row)
        {
            _settings?.SyncPrimaryProvider();
            UpdateSummary();
            _onChanged?.Invoke();
            // 等这次编辑的焦点流程走完再重排，否则正在编辑的单元格会被回收
            PostToUi(() => _view?.Refresh(), DispatcherPriority.Background);
        }

        private void CellNumberBox_KeyDown(object sender, KeyEventArgs e)
        {
            if (sender is not TextBox box) return;
            if (e.Key == Key.Enter)
            {
#if VPET_AVALONIA
                BindingOperations.GetBindingExpressionBase(box, TextBox.TextProperty)?.UpdateSource();
                Grid_Channels.Focus();
#else
                box.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
                Keyboard.ClearFocus();
#endif
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
#if VPET_AVALONIA
                BindingOperations.GetBindingExpressionBase(box, TextBox.TextProperty)?.UpdateTarget();
                Grid_Channels.Focus();
#else
                box.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
                Keyboard.ClearFocus();
#endif
                e.Handled = true;
            }
        }

        private bool FilterRow(object item)
        {
            if (item is not ChannelRow row) return false;

            if (ComboBox_TypeFilter.SelectedItem is ComboBoxItem { Tag: Setting.ChannelKind kind } && row.Node.Kind != kind)
                return false;

            var q = TextBox_Search.Text?.Trim();
            if (string.IsNullOrEmpty(q)) return true;
            return Contains(row.Name, q) || Contains(row.Node.Model, q) || Contains(row.Node.Endpoint, q) || row.Id.ToString() == q;

            static bool Contains(string? s, string q) => s?.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private void Filter_Changed(object sender, RoutedEventArgs e)
        {
            SetViewVisible(Text_SearchPlaceholder, string.IsNullOrEmpty(TextBox_Search.Text));
            if (_view is null) return;
            _view.Refresh();
            UpdateSummary();
        }

        /// <summary>
        /// 点列头排序。自己接管是为了总带上"编号"作为第二排序键，保证同优先级时顺序稳定。
        /// </summary>
        private void Grid_Channels_Sorting(object sender, DataGridSortingEventArgs e)
        {
            e.Handled = true;
            var path = e.Column.SortMemberPath;
            if (string.IsNullOrEmpty(path)) return;

#if VPET_AVALONIA
            ListSortDirection? oldDirection = _sortPath == path ? _sortDirection : null;
#else
            var oldDirection = e.Column.SortDirection;
#endif
            var direction = oldDirection == ListSortDirection.Descending
                ? ListSortDirection.Ascending
                : oldDirection == ListSortDirection.Ascending
                    ? ListSortDirection.Descending
                    // 第一次点：数值类的列默认从大到小更有用
                    : path is "Priority" or "Weight" or "RequestCount" or "LastTestSort"
                        ? ListSortDirection.Descending
                        : ListSortDirection.Ascending;

            ApplySort(e.Column, path, direction);
        }

        private void ApplySort(DataGridColumn column, string path, ListSortDirection direction)
        {
            if (_view is null) return;
#if VPET_AVALONIA
            _sortPath = path;
            _sortDirection = direction;
            using (_view.DeferRefresh())
            {
                _view.SortDescriptions.Clear();
                _view.SortDescriptions.Add(DataGridSortDescription.FromPath(path, direction));
                if (path != "Id")
                    _view.SortDescriptions.Add(DataGridSortDescription.FromPath("Id", ListSortDirection.Ascending));
            }
#else
            foreach (var c in Grid_Channels.Columns) c.SortDirection = null;
            column.SortDirection = direction;

            using (_view.DeferRefresh())
            {
                _view.SortDescriptions.Clear();
                _view.SortDescriptions.Add(new SortDescription(path, direction));
                if (path != "Id")
                    _view.SortDescriptions.Add(new SortDescription("Id", ListSortDirection.Ascending));
            }
#endif
        }

        private void CheckBox_Failover_Click(object sender, RoutedEventArgs e)
        {
            if (_settings is null) return;
            _settings.EnableFallback = CheckBox_Failover.IsChecked == true;
            _onChanged?.Invoke();
        }

        // ── 添加 ──

        private void Button_Add_Click(object sender, RoutedEventArgs e)
        {
#if VPET_AVALONIA
            var menu = new ContextMenu { Placement = PlacementMode.Bottom };
#else
            var menu = new ContextMenu { PlacementTarget = Button_Add, Placement = PlacementMode.Bottom };
#endif
            foreach (var kind in AllKinds)
            {
                var item = new MenuItem { Header = KindDisplayName(kind), Tag = kind };
                item.Click += (_, _) => OpenEditor(null, kind);
                menu.Items.Add(item);
            }
#if VPET_AVALONIA
            menu.Open(Button_Add);
#else
            menu.IsOpen = true;
#endif
        }

        // ── 行操作 ──

        private static ChannelRow? RowOf(object sender) => (sender as FrameworkElement)?.Tag as ChannelRow;

        private void Grid_Channels_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            // 双击在输入框/按钮上不算
#if VPET_AVALONIA
            if (e.Source is Visual visual && !visual.GetSelfAndVisualAncestors().Any(x => x is Button or TextBox)
#else
            if (e.OriginalSource is DependencyObject d && FindAncestor<ButtonBase>(d) is null && FindAncestor<TextBox>(d) is null
#endif
                && Grid_Channels.SelectedItem is ChannelRow row)
            {
                OpenEditor(row.Node, null);
            }
        }

        private void RowEdit_Click(object sender, RoutedEventArgs e)
        {
            if (RowOf(sender) is { } row) OpenEditor(row.Node, null);
        }

        private async void RowTest_Click(object sender, RoutedEventArgs e)
        {
            if (RowOf(sender) is { } row) await TestRowAsync(row);
        }

        private void RowToggle_Click(object sender, RoutedEventArgs e)
        {
            if (_settings is null || RowOf(sender) is not { } row) return;
#if VPET_AVALONIA
            if (!row.Node.Enabled && row.Unsupported)
            {
                _ = ShowNoticeAsync(UnsupportedChatVPetMessage);
                return;
            }
#else
            if (row.Node is Setting.ChatVPetNodeSetting { Enabled: false, UsePlugin: true } &&
                RoutedChatCore.LegacyChatVPetError(_coreProvider?.Invoke()) is { } error)
            {
                MessageBox.Show(error, T("Title", "渠道管理"));
                return;
            }
#endif
            row.Node.Enabled = !row.Node.Enabled;
            _settings.SyncFreeContainer();
            _settings.SyncPrimaryProvider();
            row.RefreshAll();
            UpdateSummary();
            _onChanged?.Invoke();
        }

        private void RowMore_Click(object sender, RoutedEventArgs e)
        {
            if (_settings is null || RowOf(sender) is not { } row) return;

#if VPET_AVALONIA
            var menu = new ContextMenu { Placement = PlacementMode.Bottom };
#else
            var menu = new ContextMenu { PlacementTarget = sender as UIElement, Placement = PlacementMode.Bottom };
#endif

            var top = new MenuItem { Header = T("Action.MakeTop", "设为最高优先级") };
            top.Click += (_, _) =>
            {
                var others = _settings.EnumerateChannels().Where(c => !ReferenceEquals(c, row.Node)).ToList();
                row.PriorityText = ((others.Count == 0 ? row.Node.Priority : others.Max(c => c.Priority)) + 1).ToString();
            };
            menu.Items.Add(top);

            var copy = new MenuItem { Header = T("Action.Copy", "复制渠道") };
            copy.Click += (_, _) =>
            {
                var clone = Setting.CloneChannel(row.Node);
                clone.Id = 0;
                clone.Name = row.Node.Name + T("CopySuffix", " - 副本");
                clone.Stats = new Setting.ChannelStats();
                // 副本默认停用：原样复制出来立刻参与路由，等于悄悄改了流量分配
                clone.Enabled = false;
                _settings.AddChannel(clone);
                ReloadRows();
                _onChanged?.Invoke();
            };
            menu.Items.Add(copy);
#if VPET_AVALONIA
            if (row.Unsupported)
                top.IsEnabled = copy.IsEnabled = false;
#endif

            var resetStats = new MenuItem { Header = T("Action.ResetStats", "清空统计") };
            resetStats.Click += (_, _) =>
            {
                row.Node.Stats = new Setting.ChannelStats();
                row.RefreshAll();
                _onChanged?.Invoke();
            };
            menu.Items.Add(resetStats);

            menu.Items.Add(new Separator());

            var delete = new MenuItem { Header = T("Action.Delete", "删除"), Foreground = new SolidColorBrush(Color.FromRgb(0xD1, 0x34, 0x38)) };
#if VPET_AVALONIA
            delete.Click += async (_, _) =>
#else
            delete.Click += (_, _) =>
#endif
            {
#if VPET_AVALONIA
                if (OwnerWindow() is not { } owner || !await NativeSettingsConfirm.ShowAsync(owner,
                    string.Format(T("Confirm.Delete", "Delete channel #{0} '{1}'?"), row.Id, row.Name),
                    T("Title", "Channel management"))) return;
#else
                var confirm = MessageBox.Show(
                    string.Format(T("Confirm.Delete", "确定删除渠道 #{0}「{1}」吗？"), row.Id, row.Name),
                    T("Title", "渠道管理"), MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (confirm != MessageBoxResult.Yes) return;
#endif
                _settings.RemoveChannel(row.Node);
                _settings.SyncPrimaryProvider();
                ReloadRows();
                _onChanged?.Invoke();
            };
            menu.Items.Add(delete);

#if VPET_AVALONIA
            menu.Open((Control)sender);
#else
            menu.IsOpen = true;
#endif
        }

#if VPET_AVALONIA
        private string UnsupportedChatVPetMessage => T("ChatVPet.Legacy", "旧插件模式仅支持 WPF。填写接口地址和模型即可改用直连。");

        private async Task ShowNoticeAsync(string message)
        {
            if (OwnerWindow() is not { } owner) return;
            var close = new Button { Content = T("Cancel", "Close"), IsDefault = true, IsCancel = true };
            var notice = new Window
            {
                Title = T("Title", "Channel management"),
                Width = 380,
                SizeToContent = SizeToContent.Height,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new StackPanel
                {
                    Margin = new Thickness(16),
                    Spacing = 12,
                    Children =
                    {
                        new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
                        close
                    }
                }
            };
            close.Click += (_, _) => notice.Close();
            await notice.ShowDialog(owner);
        }
#endif

        private async Task TestRowAsync(ChannelRow row)
        {
#if VPET_AVALONIA
            if (row.Unsupported)
            {
                await ShowNoticeAsync(UnsupportedChatVPetMessage);
                return;
            }
#endif
            var core = _coreProvider?.Invoke();
            if (core is null)
            {
#if VPET_AVALONIA
                await ShowNoticeAsync(T("NoCore", "The chat core is still starting. Try again shortly."));
#else
                MessageBox.Show(T("NoCore", "聊天核心尚未就绪，稍后再试。"), T("Title", "渠道管理"));
#endif
                return;
            }

            row.IsTesting = true;
            try
            {
                await core.TestChannelAsync(row.Node);
            }
            finally
            {
                row.IsTesting = false;
                _onChanged?.Invoke();
            }
        }

        private async void Button_TestAll_Click(object sender, RoutedEventArgs e)
        {
            var targets = _rows.Where(r => r.Enabled).ToList();
            if (targets.Count == 0) return;

            Button_TestAll.IsEnabled = false;
            try
            {
                // 限个并发：本地模型渠道同时压上去会互相拖慢，测出来的延迟没有参考价值
                using var gate = new SemaphoreSlim(3);
                await Task.WhenAll(targets.Select(async row =>
                {
                    await gate.WaitAsync();
                    try { await TestRowAsync(row); }
                    finally { gate.Release(); }
                }));
            }
            finally
            {
                Button_TestAll.IsEnabled = true;
            }
        }

        // ═══════════════════════ 编辑页 ═══════════════════════

        private void ShowList()
        {
            _modelFetchCts?.Cancel();
            SetViewVisible(Page_Editor, false);
            SetViewVisible(Page_List, true);
            _original = null;
            _draft = null;
        }

        private void OpenEditor(Setting.ChannelNodeBase? node, Setting.ChannelKind? newKind)
        {
            if (_settings is null) return;

            _original = node;
            if (node is not null)
            {
                _draft = Setting.CloneChannel(node);
            }
            else
            {
                var kind = newKind ?? Setting.ChannelKind.OpenAIChat;
                _draft = Setting.CreateChannel(kind);
                _draft.Name = string.Format(T("NewName", "{0} 渠道"), KindDisplayName(kind));
                _draft.Enabled = true;
            }

            Text_EditorTitle.Text = node is null
                ? T("Editor.AddTitle", "添加渠道")
                : string.Format(T("Editor.EditTitle", "编辑渠道 #{0} {1}"), node.Id, node.Name);

            LoadForm();
            SetViewVisible(Page_List, false);
            SetViewVisible(Page_Editor, true);
            Ed_Name.Focus();
        }

        private void Button_Back_Click(object sender, RoutedEventArgs e) => ShowList();
        private void Breadcrumb_Click(object sender, MouseButtonEventArgs e) => ShowList();

        private void LoadForm()
        {
            if (_draft is null) return;
            _loadingForm = true;
            try
            {
                var d = _draft;
                var kind = d.Kind;
                var isOpenAI = d is Setting.OpenAINodeSetting;
                var isFree = d is Setting.FreeNodeSetting;
                var isChatVPet = d is Setting.ChatVPetNodeSetting;
                var defaults = d is Setting.ChatVPetNodeSetting { UsePlugin: true } ? Setting.CreateChannel(kind) : d;
                var hasEndpoint = !isFree;

                Ed_Type.SelectedItem = Ed_Type.Items.OfType<ComboBoxItem>().FirstOrDefault(i => (Setting.ChannelKind)i.Tag == kind);
                Ed_TypeHint.Text = KindHint(kind);
                Ed_Name.Text = d.Name;

                // 地址
                SetViewVisible(Ed_UrlRow, hasEndpoint);
                SetViewVisible(Ed_UrlPreset, isOpenAI);
                // 新增或改类型时不能把示例地址直接当成用户已配置的模型服务。
                Ed_Url.Text = isChatVPet && _original is not Setting.ChatVPetNodeSetting ? "" : UrlOf(d) ?? "";
                SelectMatchingPreset();
                UpdateUrlPreview();

                // 密钥
                var key = KeyOf(d);
                SetViewVisible(Ed_KeyRow, d is Setting.OpenAINodeSetting or Setting.GeminiNodeSetting or Setting.ChatVPetNodeSetting);
                Ed_KeyHint.Text = isChatVPet ? T("ChatVPet.OptionalKey", "独立 API Key（选填）")
                    : T("Hint.ApiKey", "可填多个 Key（换行或逗号分隔），每次请求随机选用一个。");
                Ed_KeyPlain.AcceptsReturn = !isChatVPet;
                SetMaskedKey(key ?? "");
                Ed_KeyPlain.Text = key ?? "";
                // 多 Key 用明文多行框才看得清
                SetKeyPlainMode(!isChatVPet && key?.IndexOfAny(new[] { '\n', '\r' }) >= 0);

                // 模型
                SetViewVisible(Ed_ModelRow, true);
                SetViewVisible(Ed_RefreshModels, hasEndpoint);
                Ed_Model.IsEnabled = hasEndpoint;
                Ed_Model.ItemsSource = isFree ? new List<string> { "auto" } : (CachedModels(UrlOf(d)) ?? new List<string>());
                Ed_Model.Text = isFree ? "auto" : defaults.Model ?? "";
                SetViewVisible(Ed_ModelStatus, false);
                SetViewVisible(Ed_OllamaManager, d is Setting.OllamaNodeSetting);

                SetViewVisible(Ed_GeminiOpenAIAuth, d is Setting.GeminiNodeSetting);
                Ed_GeminiOpenAIAuth.IsChecked = (d as Setting.GeminiNodeSetting)?.UseOpenAIAuth == true;

                SetViewVisible(Ed_FreeQuota, isFree);
                SetViewVisible(Ed_FreeInfo, isFree);
                if (isFree) Ed_FreeInfo.Text = FreeInfoText();

                // 路由
                Ed_Enabled.IsChecked = d.Enabled;
                Ed_Priority.Text = d.Priority.ToString();
                Ed_Weight.Text = d.Weight.ToString();
                SetViewVisible(Ed_PriorityHint, !isChatVPet);
                SetViewVisible(Ed_ChatVPetRoutingHint, isChatVPet);
                SetViewVisible(Ed_PurposeRow, !isChatVPet);
                SetViewVisible(Ed_CapabilitySection, !isChatVPet);
                SetViewVisible(Ed_GenerationSection, true);
                Ed_TestLabel.Text = T("TestThis", "测试连接");
                if (!isChatVPet) RefreshPurposeChecks(Setting.GetNodePurposes(d));
                SetViewVisible(Ed_ProxyRow, hasEndpoint);
                SelectByTag(Ed_Proxy, d.ProxyMode);

                // 能力
                Ed_Streaming.IsChecked = d.EnableStreaming;
                Ed_Vision.IsChecked = d.EnableVision;
                // Free 端点后端不确定，工具调用由云端策略 + 本地探测决定，不给开关
                SetViewVisible(Ed_ToolCall, !(isFree));
                SetViewVisible(Ed_ToolCallTip, ViewIsVisible(Ed_ToolCall));
                Ed_ToolCall.IsChecked = d.EnableToolCall;
                SelectByTag(Ed_Thinking, d.ThinkingEffort);

                // 生成参数
                Ed_Advanced.Content = isChatVPet ? T("ChatVPet.Advanced", "自定义温度和最大输出（默认 0.7 和 512）")
                    : T("Field.Advanced", "自定义温度和最大输出（不勾选则不发送这两个参数）");
                Ed_Advanced.IsChecked = defaults.EnableAdvanced;
                Ed_AdvancedPanel.IsEnabled = defaults.EnableAdvanced;
                Ed_Temperature.Value = defaults.Temperature;
                Ed_TemperatureValue.Text = defaults.Temperature.ToString("0.00");
                Ed_MaxTokens.Text = defaults.MaxTokens.ToString();
                if (isChatVPet) UpdateChatVPetMode();
                ShowTestResult("", ok: null);
            }
            finally
            {
                _loadingForm = false;
            }
            if (_draft is Setting.OpenAINodeSetting) _ = EnsurePresetsAsync();
        }

        /// <summary>把表单写回草稿。返回错误信息，null 表示没问题。</summary>
        private string? CollectForm(bool validate = true)
        {
            if (_draft is null) return "no draft";
            var d = _draft;

            d.Name = (Ed_Name.Text ?? "").Trim();
            if (string.IsNullOrEmpty(d.Name)) d.Name = KindDisplayName(d.Kind);

            var legacy = d is Setting.ChatVPetNodeSetting && IsLegacyChatVPet;
#if VPET_AVALONIA
            if (validate && legacy && Ed_Enabled.IsChecked == true) return UnsupportedChatVPetMessage;
#else
            if (validate && legacy && Ed_Enabled.IsChecked == true &&
                RoutedChatCore.LegacyChatVPetError(_coreProvider?.Invoke()) is { } error) return error;
#endif
            if (d is not Setting.FreeNodeSetting && !legacy)
            {
                var url = (Ed_Url.Text ?? "").Trim();
                SetUrl(d, url);
                if (validate && (d is Setting.ChatVPetNodeSetting ? ChatVPetChatCore.BaseUrl(url) == null :
                    !(Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))))
                    return T("Error.Url", "API 地址无效，需要以 http:// 或 https:// 开头");

                d.Model = (Ed_Model.Text ?? "").Trim();
                if (validate && d is Setting.ChatVPetNodeSetting && d.Model.Length == 0)
                    return LanguageHelper.Get("QuickSetup.ModelRequired", Lang, "请选择或填写模型。");
            }

            var key = ViewIsVisible(Ed_KeyPlain) ? Ed_KeyPlain.Text ?? "" : GetMaskedKey();
            switch (d)
            {
                case Setting.ChatVPetNodeSetting cv:
                    if (legacy) cv.ApiUrl = "";
                    cv.ApiKey = legacy ? null : key.Trim();
                    break;
                case Setting.OpenAINodeSetting o: o.ApiKey = key.Trim(); break;
                case Setting.GeminiNodeSetting g:
                    g.ApiKey = key.Trim();
                    g.UseOpenAIAuth = Ed_GeminiOpenAIAuth.IsChecked == true;
                    break;
            }

            d.Enabled = Ed_Enabled.IsChecked == true;

            if (int.TryParse(Ed_Priority.Text, out var priority)) d.Priority = priority;
            else if (validate) return T("Error.Priority", "优先级必须是整数");

            if (int.TryParse(Ed_Weight.Text, out var weight) && weight >= 0) d.Weight = weight;
            else if (validate) return T("Error.Weight", "权重必须是不小于 0 的整数");

            if (legacy) return null;
            if (Ed_Proxy.SelectedItem is ComboBoxItem { Tag: Setting.ChannelProxyMode proxy }) d.ProxyMode = proxy;
            if (d is Setting.ChatVPetNodeSetting) return CollectGeneration(d, validate);

            if (Ed_AllPurposes.IsChecked == true)
            {
                Setting.ApplyPurposes(d, Array.Empty<string>());
            }
            else
            {
                // 置灰的旧用途键也算数（IsEnabled=false 只是不让改，不是没勾）
                var selected = Ed_PurposeList.Children.OfType<CheckBox>()
                    .Where(c => c.IsChecked == true).Select(c => (string)c.Tag!).ToList();
                if (validate && selected.Count == 0)
                    return T("Error.Purpose", "至少勾选一个用途，或选「无限制」");
                Setting.ApplyPurposes(d, selected);
            }
            d.EnableStreaming = Ed_Streaming.IsChecked == true;
            d.EnableVision = Ed_Vision.IsChecked == true;
            d.EnableToolCall = d is not Setting.FreeNodeSetting && Ed_ToolCall.IsChecked == true;
            if (Ed_Thinking.SelectedItem is ComboBoxItem { Tag: Setting.ThinkingEffort effort }) d.ThinkingEffort = effort;

            return CollectGeneration(d, validate);
        }

        private string? CollectGeneration(Setting.ChannelNodeBase d, bool validate)
        {
            d.EnableAdvanced = Ed_Advanced.IsChecked == true;
            d.Temperature = Math.Round(Ed_Temperature.Value, 2);
            if (int.TryParse(Ed_MaxTokens.Text, out var maxTokens) && maxTokens > 0) d.MaxTokens = maxTokens;
            else if (validate && d.EnableAdvanced) return T("Error.MaxTokens", "最大输出必须是正整数");

            return null;
        }

        private void Ed_Type_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loadingForm || _draft is null) return;
            if (Ed_Type.SelectedItem is not ComboBoxItem { Tag: Setting.ChannelKind kind } || kind == _draft.Kind) return;

            CollectForm(validate: false);
            _modelFetchCts?.Cancel();
            var previousKind = _draft.Kind;
            _draft = Setting.ConvertChannel(_draft, kind);
            if ((previousKind == Setting.ChannelKind.ChatVPet || kind == Setting.ChannelKind.ChatVPet) &&
                _draft.Name == string.Format(T("NewName", "{0} 渠道"), KindDisplayName(previousKind)))
                _draft.Name = string.Format(T("NewName", "{0} 渠道"), KindDisplayName(kind));
            LoadForm();
        }

        private void Ed_Url_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (_loadingForm) return;
            if (_draft is Setting.ChatVPetNodeSetting)
            {
                _modelFetchCts?.Cancel();
                SetViewVisible(Ed_ModelStatus, false);
                UpdateChatVPetMode();
                ShowTestResult("", ok: null);
            }
            SelectMatchingPreset();
            UpdateUrlPreview();
        }

        // 仅原有的 WPF 插件节点可继续留空。新建、直连节点清空地址时应报错，避免意外切换账户。
        private bool IsLegacyChatVPet => _original is Setting.ChatVPetNodeSetting { UsePlugin: true }
            && string.IsNullOrWhiteSpace(Ed_Url.Text);

        private void UpdateChatVPetMode()
        {
            var legacy = IsLegacyChatVPet;
            SetViewVisible(Ed_KeyRow, !legacy);
            SetViewVisible(Ed_ModelRow, !legacy);
            SetViewVisible(Ed_ProxyRow, !legacy);
            SetViewVisible(Ed_GenerationSection, !legacy);
            Ed_TypeHint.Text = legacy ? T("ChatVPet.Legacy", "旧插件模式仅支持 WPF。填写接口地址和模型即可改用直连。")
                : KindHint(Setting.ChannelKind.ChatVPet);
#if !VPET_AVALONIA
            Ed_TestLabel.Text = legacy ? T("ChatVPet.Test", "检查就绪状态") : T("TestThis", "测试连接");
            if (legacy) Ed_TypeHint.Text += " " + T("ChatVPet.TestHint", "仅检查插件是否就绪，不发送对话请求。");
#endif
        }

        /// <summary>地址下方实时显示"实际会请求哪里"，填 base URL 还是完整端点都一目了然。</summary>
        private void UpdateUrlPreview()
        {
            if (_draft is null) return;
            var url = (Ed_Url.Text ?? "").Trim();
            string? actual = null;

            if (!string.IsNullOrEmpty(url))
            {
                switch (_draft)
                {
                    case Setting.ChatVPetNodeSetting:
                        if (ChatVPetChatCore.BaseUrl(url) is { } endpoint) actual = endpoint + "/chat/completions";
                        break;
                    case Setting.OpenAINodeSetting o:
                        actual = OpenAIChatCore.BuildEndpointUrl(new Setting.OpenAINodeSetting { Url = url, ApiFormat = o.ApiFormat });
                        break;
                    case Setting.OllamaNodeSetting:
                        actual = url.TrimEnd('/') + "/api/chat";
                        break;
                    case Setting.LMStudioNodeSetting:
                    {
                        var b = url.TrimEnd('/');
                        actual = b.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase) ? b
                            : (b.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? b : b + "/v1") + "/chat/completions";
                        break;
                    }
                }
            }

            Ed_UrlPreview.Text = actual is null
                ? (_draft is Setting.GeminiNodeSetting ? T("Hint.GeminiUrl", "填到版本号即可，例如 https://generativelanguage.googleapis.com/v1beta") : "")
                : string.Format(T("Hint.ActualUrl", "实际请求：{0}"), actual);
            SetViewVisible(Ed_UrlPreview, !(string.IsNullOrEmpty(Ed_UrlPreview.Text)));
        }

        private async Task EnsurePresetsAsync()
        {
            if (_presets is not null) return;
            try
            {
                _presets = await ApiPresetManager.GetPresetsAsync();
            }
            catch (Exception ex)
            {
                Logger.Log($"加载 API 预设失败: {ex.Message}");
                return;
            }

            _loadingForm = true;
            try
            {
                Ed_UrlPreset.Items.Clear();
                Ed_UrlPreset.Items.Add(new ComboBoxItem { Content = "--" });
                foreach (var category in _presets?.Categories ?? new List<ApiPresetCategory>())
                {
                    Ed_UrlPreset.Items.Add(new ComboBoxItem { Content = $"— {category.Name} —", IsEnabled = false });
                    foreach (var preset in category.Presets)
                        Ed_UrlPreset.Items.Add(new ComboBoxItem { Content = preset.Name, Tag = preset });
                }
                SelectMatchingPreset();
            }
            finally
            {
                _loadingForm = false;
            }
        }

        private void SelectMatchingPreset()
        {
            var url = (Ed_Url.Text ?? "").Trim().TrimEnd('/');
            var wasLoading = _loadingForm;
            _loadingForm = true;
            try
            {
                Ed_UrlPreset.SelectedItem =
                    Ed_UrlPreset.Items.OfType<ComboBoxItem>().FirstOrDefault(i =>
                        i.Tag is ApiPresetItem p && !string.IsNullOrEmpty(p.Url) &&
                        url.StartsWith(p.Url.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
                    ?? Ed_UrlPreset.Items.OfType<ComboBoxItem>().FirstOrDefault();
            }
            finally
            {
                _loadingForm = wasLoading;
            }
        }

        private void Ed_UrlPreset_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loadingForm || Ed_UrlPreset.SelectedItem is not ComboBoxItem { Tag: ApiPresetItem preset }) return;

            _loadingForm = true;
            try
            {
                Ed_Url.Text = preset.Url;
                if (!string.IsNullOrEmpty(preset.DefaultModel))
                    Ed_Model.Text = preset.DefaultModel;
                if (preset.Models is { Count: > 0 } && (Ed_Model.ItemsSource as IEnumerable<string>)?.Any() != true)
                    Ed_Model.ItemsSource = preset.Models;
            }
            finally
            {
                _loadingForm = false;
            }
            UpdateUrlPreview();
        }

        private void Ed_KeyToggle_Click(object sender, RoutedEventArgs e)
            => SetKeyPlainMode(!ViewIsVisible(Ed_KeyPlain));

        private string GetMaskedKey()
        {
#if VPET_AVALONIA
            return Ed_KeyPassword.Text ?? "";
#else
            return Ed_KeyPassword.Password;
#endif
        }

        private void SetMaskedKey(string key)
        {
#if VPET_AVALONIA
            Ed_KeyPassword.Text = key;
#else
            Ed_KeyPassword.Password = key;
#endif
        }

        private void SetKeyPlainMode(bool plain)
        {
            if (plain)
            {
                if (ViewIsVisible(Ed_KeyPassword)) Ed_KeyPlain.Text = GetMaskedKey();
                SetViewVisible(Ed_KeyPassword, false);
                SetViewVisible(Ed_KeyPlain, true);
            }
            else
            {
                if (ViewIsVisible(Ed_KeyPlain)) SetMaskedKey(Ed_KeyPlain.Text ?? "");
                SetViewVisible(Ed_KeyPlain, false);
                SetViewVisible(Ed_KeyPassword, true);
            }
#if VPET_AVALONIA
            Ed_KeyToggle.Content = plain ? "\uECB7" : "\uECB5"; // Remix Icon eye-off-line / eye-line
#else
            Ed_KeyToggle.Content = plain ? "" : ""; // Hide / View
#endif
        }

        private async void Ed_RefreshModels_Click(object sender, RoutedEventArgs e)
        {
            if (_draft is null) return;
            if (_draft is Setting.ChatVPetNodeSetting &&
                (!Uri.TryCreate(Ed_Url.Text?.Trim(), UriKind.Absolute, out var endpoint) || endpoint.Scheme is not ("http" or "https")))
            {
                ShowModelStatus(T("Error.Url", "API 地址无效，需要以 http:// 或 https:// 开头"), error: true);
                return;
            }
            CollectForm(validate: false);

            var core = _coreProvider?.Invoke();
            if (core is null)
            {
                ShowModelStatus(T("NoCore", "聊天核心尚未就绪，稍后再试。"), error: true);
                return;
            }

            _modelFetchCts?.Cancel();
            _modelFetchCts = new CancellationTokenSource();
            var token = _modelFetchCts.Token;
            var draft = _draft;

            Ed_RefreshModels.IsEnabled = false;
            ShowModelStatus(T("Models.Fetching", "正在获取模型列表…"), error: false);
            try
            {
                var models = await core.FetchModelsAsync(draft, token);
                if (token.IsCancellationRequested || !ReferenceEquals(draft, _draft)) return;

                var current = Ed_Model.Text;
                Ed_Model.ItemsSource = models;
                Ed_Model.Text = string.IsNullOrWhiteSpace(current) && models.Count > 0 ? models[0] : current;
                SaveCachedModels(UrlOf(draft), models);
                ShowModelStatus(string.Format(T("Models.Fetched", "获取到 {0} 个模型"), models.Count), error: false);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (ReferenceEquals(draft, _draft))
                    ShowModelStatus(string.Format(T("Models.Failed", "获取失败：{0}"), ex.Message), error: true);
            }
            finally
            {
                Ed_RefreshModels.IsEnabled = true;
            }
        }

        private void Ed_OllamaManager_Click(object sender, RoutedEventArgs e)
        {
            if (_settings is null || _draft is not { } draft) return;

            var url = Ed_Url.Text.Trim();
            if (!IsDeployUrl(url))
            {
                ShowDeployUrlError();
                return;
            }

            winOllamaManager.Open(OwnerWindow(), _settings, url, Ed_Model.Text,
                (model, chosenUrl) => ApplyOllamaChoice(draft, model, chosenUrl));
        }

        private void Button_LocalDeploy_Click(object sender, RoutedEventArgs e)
        {
            if (_settings is null) return;

            var node = FirstOllamaChannel();
            var url = node?.Endpoint?.Trim() ?? "";
            if (!IsDeployUrl(url))
            {
                OpenEditor(node, null);
                ShowDeployUrlError();
                return;
            }

            winOllamaManager.Open(OwnerWindow(), _settings, url, node?.Model, ApplyDeployChoice);
        }

        /// <summary>列表页的入口没有打开的渠道：选好模型才进 Ollama 渠道的编辑页，保存前什么都不写。</summary>
        private bool ApplyDeployChoice(string model, string url)
        {
            if (_draft is null)
            {
                var node = FirstOllamaChannel();
                OpenEditor(node, node is null ? Setting.ChannelKind.Ollama : null);
            }
            // 窗口不挡设置页，这时可能正在编辑别的类型的渠道，没保存的内容不能换掉
            return _draft is { Kind: Setting.ChannelKind.Ollama } draft && ApplyOllamaChoice(draft, model, url);
        }

        private Setting.ChannelNodeBase? FirstOllamaChannel()
            => _settings?.EnumerateChannels().FirstOrDefault(c => c.Kind == Setting.ChannelKind.Ollama);

        private static bool IsDeployUrl(string url)
            => url.Length == 0 || (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https");

        private void ShowDeployUrlError()
            => ShowModelStatus(T("OllamaInvalidUrl", "接口地址不对，改好后再打开一键化本地部署。"), error: true);

        private bool ApplyOllamaChoice(Setting.ChannelNodeBase draft, string model, string url)
        {
            // 部署窗口不挡设置页，用户可能已经切到别的渠道
            if (!ReferenceEquals(draft, _draft)) return false;

            Ed_Url.Text = url;
            Ed_Model.Text = model;
            ShowModelStatus(string.Format(T("OllamaChosen", "已选用 {0}，保存后生效。"), model), error: false);
            return true;
        }

        private void ShowModelStatus(string text, bool error)
        {
            Ed_ModelStatus.Text = text;
            Ed_ModelStatus.Foreground = error ? new SolidColorBrush(Color.FromRgb(0xD1, 0x34, 0x38)) : SecondaryTextBrush();
            SetViewVisible(Ed_ModelStatus, true);
        }

        private void Ed_Advanced_Click(object sender, RoutedEventArgs e)
            => Ed_AdvancedPanel.IsEnabled = Ed_Advanced.IsChecked == true;

        private void Ed_Temperature_ValueChanged(object sender, TemperatureChangedEventArgs e)
        {
            if (Ed_TemperatureValue is not null)
                Ed_TemperatureValue.Text = e.NewValue.ToString("0.00");
        }

        private async void Ed_Test_Click(object sender, RoutedEventArgs e)
        {
            if (_draft is null) return;
            var error = CollectForm();
            if (error is not null)
            {
                ShowTestResult(error, ok: false);
                return;
            }

            var core = _coreProvider?.Invoke();
            if (core is null)
            {
                ShowTestResult(T("NoCore", "聊天核心尚未就绪，稍后再试。"), ok: false);
                return;
            }

            var draft = _draft;
            Ed_Test.IsEnabled = false;
            ShowTestResult(T("Test.Running", "测试中…"), ok: null);
            try
            {
                // 测的是草稿：保存前就能验证改动对不对，不影响正在用的渠道
                var result = await core.TestChannelAsync(Setting.CloneChannel(draft));
                if (!ReferenceEquals(draft, _draft)) return;
                ShowTestResult(result.Success
                        ? draft switch
                        {
                            Setting.ChatVPetNodeSetting { UsePlugin: true } => T("ChatVPet.Ready", "ChatVPetProcess 已就绪，未发送对话请求。"),
                            Setting.ChatVPetNodeSetting => T("ChatVPet.ModelFound", "已在模型列表中找到该模型，未发起推理。"),
                            _ => string.Format(T("Test.Ok", "✓ 可用 · {0} 毫秒 · 回复：{1}"), result.LatencyMs, Truncate(result.Reply, 40))
                        }
                        : string.Format(T("Test.Fail", "✗ 失败 · {0}"), result.Error),
                    result.Success);
            }
            finally
            {
                Ed_Test.IsEnabled = true;
            }
        }

        private void ShowTestResult(string text, bool? ok)
        {
            Ed_TestResult.Text = text;
#if VPET_AVALONIA
            ToolTip.SetTip(Ed_TestResult, text);
#else
            Ed_TestResult.ToolTip = text;
#endif
            Ed_TestResult.Foreground = ok switch
            {
                true => new SolidColorBrush(Color.FromRgb(0x10, 0x7C, 0x10)),
                false => new SolidColorBrush(Color.FromRgb(0xD1, 0x34, 0x38)),
                _ => SecondaryTextBrush()
            };
        }

        private void Ed_Save_Click(object sender, RoutedEventArgs e)
        {
            if (_settings is null || _draft is null) return;

            var error = CollectForm();
            if (error is not null)
            {
                ShowTestResult(error, ok: false);
                return;
            }

            Setting.ChannelNodeBase saved;
            if (_original is null)
            {
                _settings.AddChannel(_draft);
                saved = _draft;
            }
            else if (_original.GetType() == _draft.GetType())
            {
                // 原地写回：路由按节点对象缓存了工作 core，换对象就得重建
                Setting.CopyChannelInto(_draft, _original);
                saved = _original;
            }
            else
            {
                _settings.ReplaceChannel(_original, _draft);
                saved = _draft;
            }

            _settings.SyncFreeContainer();
            _settings.SyncPrimaryProvider();
            _onChanged?.Invoke();

            ShowList();
            ReloadRows();
            Grid_Channels.SelectedItem = _rows.FirstOrDefault(r => ReferenceEquals(r.Node, saved));
#if VPET_AVALONIA
            Grid_Channels.ScrollIntoView(Grid_Channels.SelectedItem ?? _rows.FirstOrDefault(), null);
#else
            Grid_Channels.ScrollIntoView(Grid_Channels.SelectedItem ?? _rows.FirstOrDefault());
#endif
        }

        // ═══════════════════════ 本地化 / 下拉项 ═══════════════════════

        public void RefreshLanguage()
        {
            _freeQuota.Refresh();
            Col_Name.Header = T("Col.Name", "名称");
            Col_Type.Header = T("Col.Type", "类型");
            Col_Status.Header = T("Col.Status", "状态");
            Col_Mode.Header = T("Col.Mode", "用途");
            Col_Priority.Header = T("Col.Priority", "优先级");
            Col_Weight.Header = T("Col.Weight", "权重");
            Col_Usage.Header = T("Col.Usage", "已用");
            Col_Latency.Header = T("Col.Latency", "响应");
            Col_LastTest.Header = T("Col.LastTest", "上次测试");
            Col_Actions.Header = T("Col.Actions", "操作");
            var failoverTip = T("FailoverTip", "关闭时只用首选渠道。开启后，失败时按优先级切换渠道，已经开始输出的回复不会切换。")
                + "\n" + T("ChatVPet.NoFallback", "ChatVPet 请求失败后不会自动切换渠道。");
#if VPET_AVALONIA
            ToolTip.SetTip(CheckBox_Failover, failoverTip);
#else
            CheckBox_Failover.ToolTip = failoverTip;
#endif

            var filterKind = (ComboBox_TypeFilter.SelectedItem as ComboBoxItem)?.Tag;
            ComboBox_TypeFilter.Items.Clear();
            ComboBox_TypeFilter.Items.Add(new ComboBoxItem { Content = T("Filter.AllTypes", "全部类型") });
            foreach (var kind in AllKinds)
                ComboBox_TypeFilter.Items.Add(new ComboBoxItem { Content = KindDisplayName(kind), Tag = kind });
            ComboBox_TypeFilter.SelectedItem = ComboBox_TypeFilter.Items.OfType<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag, filterKind))
                                               ?? ComboBox_TypeFilter.Items[0];

            Fill(Ed_Type, AllKinds.Select(k => (KindDisplayName(k), (object)k)));
            Fill(Ed_Proxy, new (string, object)[]
            {
                (LanguageHelper.Get("ChannelProxyMode.FollowDefault", Lang, "跟随默认"), Setting.ChannelProxyMode.FollowDefault),
                (LanguageHelper.Get("ChannelProxyMode.Direct", Lang, "直连"), Setting.ChannelProxyMode.Direct),
                (LanguageHelper.Get("ChannelProxyMode.ForceProxy", Lang, "强制代理"), Setting.ChannelProxyMode.ForceProxy)
            });
            Fill(Ed_Thinking, new (string, object)[]
            {
                (LanguageHelper.Get("ThinkingEffort.Default", Lang, "默认（不发送）"), Setting.ThinkingEffort.Default),
                (LanguageHelper.Get("ThinkingEffort.Minimal", Lang, "最小"), Setting.ThinkingEffort.Minimal),
                (LanguageHelper.Get("ThinkingEffort.Low", Lang, "低"), Setting.ThinkingEffort.Low),
                (LanguageHelper.Get("ThinkingEffort.Medium", Lang, "中"), Setting.ThinkingEffort.Medium),
                (LanguageHelper.Get("ThinkingEffort.High", Lang, "高"), Setting.ThinkingEffort.High)
            });

            foreach (var row in _rows) row.RefreshAll();
            UpdateSummary();
            if (_draft is not null) LoadForm();
        }

        /// <summary>
        /// 按当前用途注册表重建复选框（内置 + 已启用插件注册的）。
        /// 注册表外的旧键（插件刚被停用/卸载）保留为置灰勾选 —— 不让改，也不静默丢用户配置。
        /// </summary>
        private void RefreshPurposeChecks(IReadOnlyList<string> selected)
        {
            var purposes = ChannelPurposeRegistry.GetPurposes(T);
            var known = new HashSet<string>(purposes.Select(p => p.Key));
            // 顶层两项并列：「无限制」= 空 Purposes；「可选用途」= 勾了至少一项。
            // 收起 ⇔ 无限制：平时明细只跟着「可选用途」亮起展开，互不吓人。
            Ed_AllPurposes.IsChecked = selected.Count == 0;
            Ed_PurposeToggle.IsChecked = selected.Count > 0;
            SetPurposeExpanded(selected.Count > 0);
            Ed_PurposeList.Children.Clear();
            foreach (var p in purposes)
            {
                var box = new CheckBox
                {
                    Content = p.DisplayName,
                    Tag = p.Key,
#if VPET_AVALONIA
                    Classes = { "ModernCheckBox" },
#else
                    Style = TryFindResource("ModernCheckBox") as Style,
#endif
                    FontSize = 13,
                    Margin = new Thickness(0, 0, 0, 4),
                    IsChecked = selected.Contains(p.Key),
#if !VPET_AVALONIA
                    ToolTip = p.IsFromPlugin ? null : T("Purpose.BuiltInTip", "聊天、总结、记忆由宿主内置提供")
#endif
                };
#if VPET_AVALONIA
                if (!p.IsFromPlugin)
                    ToolTip.SetTip(box, T("Purpose.BuiltInTip", "Chat, summary, and memory are provided by the host."));
#endif
                box.Click += Ed_PurposeCheck_Click;
                Ed_PurposeList.Children.Add(box);
            }
            foreach (var key in selected.Where(k => !known.Contains(k)))
            {
                Ed_PurposeList.Children.Add(new CheckBox
                {
                    Content = $"{key}（{T("Purpose.Missing", "提供它的插件未启用")}）",
                    Tag = key,
#if VPET_AVALONIA
                    Classes = { "ModernCheckBox" },
#else
                    Style = TryFindResource("ModernCheckBox") as Style,
#endif
                    FontSize = 13,
                    Margin = new Thickness(0, 0, 0, 4),
                    IsChecked = true,
                    IsEnabled = false
                });
            }
            UpdatePurposeHint();
        }

        /// <summary>用途明细的展开/收起。收起时明细藏起来，顶层只剩「无限制 / 可选用途」两项并列。</summary>
        private void SetPurposeExpanded(bool expanded)
        {
            SetViewVisible(Ed_PurposeList, expanded);
            SetViewVisible(Ed_PurposeHint, false);
        }

        private void UpdatePurposeHint()
        {
            var anyChecked = Ed_PurposeList.Children.OfType<CheckBox>().Any(c => c.IsChecked == true);
            if (Ed_PurposeToggle.IsChecked == true && !anyChecked && ViewIsVisible(Ed_PurposeList))
            {
                // 「可选用途」开着但一个都没勾：提示去勾选，别急着收回——用户可能正要点
                Ed_PurposeHint.Text = T("Purpose.HintError", "至少勾选一个用途，或选「无限制」");
                SetViewVisible(Ed_PurposeHint, true);
                return;
            }
            SetViewVisible(Ed_PurposeHint, false);
        }

        private void Ed_AllPurposes_Click(object sender, RoutedEventArgs e)
        {
            if (Ed_AllPurposes.IsChecked == true)
            {
                // 选「无限制」：关掉「可选用途」、清空各项、收起明细
                Ed_PurposeToggle.IsChecked = false;
                foreach (var box in Ed_PurposeList.Children.OfType<CheckBox>())
                    if (box.IsEnabled) box.IsChecked = false;
                SetPurposeExpanded(false);
            }
            else if (Ed_PurposeToggle.IsChecked != true)
            {
                // 两项都不亮不合法，弹回「无限制」
                Ed_AllPurposes.IsChecked = true;
            }
        }

        private void Ed_PurposeToggle_Click(object sender, RoutedEventArgs e)
        {
            if (Ed_PurposeToggle.IsChecked == true)
            {
                // 选「可选用途」：取消「无限制」、展开明细
                Ed_AllPurposes.IsChecked = false;
                SetPurposeExpanded(true);
                UpdatePurposeHint();   // 展开时若一项都没勾会自动收回无限制
            }
            else
            {
                // 关掉「可选用途」：清空各项、收起，回到「无限制」
                foreach (var box in Ed_PurposeList.Children.OfType<CheckBox>())
                    if (box.IsEnabled) box.IsChecked = false;
                Ed_AllPurposes.IsChecked = true;
                SetPurposeExpanded(false);
            }
        }

        private void Ed_PurposeCheck_Click(object sender, RoutedEventArgs e)
        {
            if (Ed_PurposeList.Children.OfType<CheckBox>().Any(c => c.IsEnabled && c.IsChecked == true))
            {
                // 勾了至少一项：可选用途亮着，无限制取消
                Ed_AllPurposes.IsChecked = false;
                Ed_PurposeToggle.IsChecked = true;
            }
            else if (Ed_PurposeToggle.IsChecked == true)
            {
                // 最后一项勾选被取消：按「全部取消勾选自动选中无限制」收回
                Ed_PurposeToggle.IsChecked = false;
                Ed_AllPurposes.IsChecked = true;
                SetPurposeExpanded(false);
            }
            UpdatePurposeHint();
        }

        private void Fill(ComboBox box, IEnumerable<(string Text, object Tag)> items)
        {
            var selected = (box.SelectedItem as ComboBoxItem)?.Tag;
            var wasLoading = _loadingForm;
            _loadingForm = true;
            try
            {
                box.Items.Clear();
                foreach (var (text, tag) in items)
                    box.Items.Add(new ComboBoxItem { Content = text, Tag = tag });
                if (selected is not null) SelectByTag(box, selected);
            }
            finally
            {
                _loadingForm = wasLoading;
            }
        }

        private static void SelectByTag(ComboBox box, object tag)
            => box.SelectedItem = box.Items.OfType<ComboBoxItem>().FirstOrDefault(i => Equals(i.Tag, tag));

        private string KindDisplayName(Setting.ChannelKind kind) => kind switch
        {
            Setting.ChannelKind.OpenAIChat => "OpenAI Chat Completions",
            Setting.ChannelKind.OpenAIResponses => "OpenAI Responses",
            Setting.ChannelKind.Gemini => "Gemini",
            Setting.ChannelKind.Ollama => "Ollama",
            Setting.ChannelKind.LMStudio => "LM Studio",
            Setting.ChannelKind.ChatVPet => "ChatVPet",
            _ => T("Kind.Free", "Free（免费）")
        };

        private string KindHint(Setting.ChannelKind kind) => kind switch
        {
            Setting.ChannelKind.OpenAIChat => T("KindHint.OpenAIChat", "POST /v1/chat/completions。绝大多数 OpenAI 兼容服务（中转站、DeepSeek、Qwen、vLLM…）用这个。"),
            Setting.ChannelKind.OpenAIResponses => T("KindHint.OpenAIResponses", "POST /v1/responses。OpenAI 新接口，推理模型和内置工具走这里；只有服务端支持 Responses 时才选。"),
            Setting.ChannelKind.Gemini => T("KindHint.Gemini", "Google Gemini 原生接口。"),
            Setting.ChannelKind.Ollama => T("KindHint.Ollama", "本地 Ollama（/api/chat）。"),
            Setting.ChannelKind.LMStudio => T("KindHint.LMStudio", "本地 LM Studio（OpenAI 兼容）。"),
            Setting.ChannelKind.ChatVPet => T("ChatVPet.DirectHint", "请先启动 ChatVPet 模型服务，填写实际地址和模型名。本机示例 http://127.0.0.1:8080/v1。仅文字主对话，服务方计费。测试只查询模型列表。"),
            _ => T("KindHint.Free", "无需地址和密钥，模型由服务端分配。命中缓存的输入 token 按 1/4 扣减额度。")
        };

        private string FreeInfoText()
        {
            try
            {
                var config = FreeConfigManager.GetChatConfig();
                if (config is null) return T("Free.NotReady", "免费服务配置尚未下载完成。");
                var desc = FreeConfigManager.GetDescription(config, Lang);
                var provider = FreeConfigManager.GetProviderInfo(config, Lang);
                return string.Join("\n", new[] { desc, provider }.Where(s => !string.IsNullOrWhiteSpace(s)));
            }
            catch
            {
                return "";
            }
        }

        // ═══════════════════════ 小工具 ═══════════════════════

        private static string? UrlOf(Setting.ChannelNodeBase node) => node switch
        {
            Setting.OpenAINodeSetting o => o.Url,
            Setting.GeminiNodeSetting g => g.Url,
            Setting.OllamaNodeSetting o => o.Url,
            Setting.LMStudioNodeSetting l => l.Url,
            Setting.ChatVPetNodeSetting cv => cv.ApiUrl,
            _ => null
        };

        private static void SetUrl(Setting.ChannelNodeBase node, string url)
        {
            switch (node)
            {
                case Setting.OpenAINodeSetting o: o.Url = url; break;
                case Setting.GeminiNodeSetting g: g.Url = url; break;
                case Setting.OllamaNodeSetting o: o.Url = url; break;
                case Setting.LMStudioNodeSetting l: l.Url = url; break;
                case Setting.ChatVPetNodeSetting cv: cv.ApiUrl = url; break;
            }
        }

        private static string? KeyOf(Setting.ChannelNodeBase node) => node switch
        {
            Setting.OpenAINodeSetting o => o.ApiKey,
            Setting.GeminiNodeSetting g => g.ApiKey,
            Setting.ChatVPetNodeSetting cv => cv.ApiKey,
            _ => null
        };

        /// <summary>模型列表缓存按"主机:端口"共享：同一个中转站的多个渠道不用各拉一遍。</summary>
        private static string? CacheKeyOf(string? url)
            => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? $"{uri.Host}_{uri.Port}" : null;

        private List<string>? CachedModels(string? url)
        {
            var key = CacheKeyOf(url);
            if (key is null || _settings?.ModelCache?.Cache is not { } cache) return null;
            return cache.Values.FirstOrDefault(e => e.CacheKey == key)?.Models;
        }

        private void SaveCachedModels(string? url, List<string> models)
        {
            var key = CacheKeyOf(url);
            if (key is null || models.Count == 0 || _settings is null) return;
            _settings.ModelCache ??= new Setting.ModelCacheSetting();
            var cache = _settings.ModelCache.Cache;

            var entry = cache.Values.FirstOrDefault(e => e.CacheKey == key);
            if (entry is null)
            {
                entry = new Setting.ModelCacheEntry { CacheKey = key, CreatedAt = DateTime.Now };
                cache[key] = entry;
            }
            entry.Models = models;
            entry.UpdatedAt = DateTime.Now;
            _onChanged?.Invoke();
        }

        private static string Truncate(string? s, int max)
            => string.IsNullOrEmpty(s) ? "" : s.Length <= max ? s : s.Substring(0, max) + "…";

#if !VPET_AVALONIA
        private static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
        {
            while (d is not null)
            {
                if (d is T t) return t;
                d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d);
            }
            return null;
        }
#endif
    }
}
