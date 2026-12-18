namespace GameAccelerator;

public partial class MainForm : Form
{
    private AppConfig _cfg = new();
    private List<NodeInfo> _nodes = new();
    private List<AccelItem> _items = new();
    private MihomoManager? _mihomo;
    private readonly string _cfgPath;
    private readonly string _mihomoConfigPath;

    // 控件
    private ListView _lstItems = null!;
    private ImageList _imgList = new() { ImageSize = new Size(20, 20), ColorDepth = ColorDepth.Depth32Bit };
    /// <summary>
    /// 共享 HttpClient。必须带 Clash 的 User-Agent —— 很多机场按 UA 决定返回格式，
    /// 不带 UA 会拿到错误格式或被拒绝。
    /// 用 clash-verge 而不是 ClashforWindows：有的机场按 UA 发格式，
    /// 对 CFW 返回"不支持本机场协议"的占位假节点（127.0.0.1:65535），对 clash-verge 则返回真节点。
    /// </summary>
    private static readonly HttpClient _http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("clash-verge/v2.0.0");
        c.DefaultRequestHeaders.Accept.ParseAdd("*/*");
        return c;
    }
    /// <summary>行高占位图（20x20 透明），让所有 ListView 行高统一为 23px</summary>
    private static readonly ImageList _rowHeightIcons = CreateRowHeightIcons();

    /// <summary>
    /// 给控件开双缓冲（DoubleBuffered 是 protected 属性，只能反射设）。
    ///
    /// 为什么必要：节点页里的订阅列表和手动节点列表是普通 ListView，未开双缓冲时
    /// 切 Tab 会先把整块区域刷成白底再逐行画内容，人眼就是“切过去了但内容晚一拍才出来”。
    /// 实测（切换 5 次）：未开双缓冲出现过 569ms 的尖峰，其余 15~27ms。
    /// </summary>
    private static void EnableDoubleBuffer(Control c)
    {
        try
        {
            typeof(Control)
                .GetProperty("DoubleBuffered", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                ?.SetValue(c, true);
        }
        catch { /* 反射失败不影响功能 */ }
    }

    private static ImageList CreateRowHeightIcons()
    {
        var bmp = new Bitmap(20, 20);
        using (var g = Graphics.FromImage(bmp)) g.Clear(Color.Transparent);
        var list = new ImageList { ImageSize = new Size(20, 20), ColorDepth = ColorDepth.Depth32Bit };
        list.Images.Add(bmp);
        return list;
    }

    /// <summary>
    /// 节点列表用的旗帜图标集（SmallImageList）：矢量绘制，按地区懒加载。
    /// 第 0 张是透明占位（无地区时用，保证行高与其他行一致）。
    /// 不用 emoji：ListView 的 GDI 绘制在 23px 行高下会把旗帜 emoji 插值成灰白一片。
    /// </summary>
    private readonly ImageList _flagIcons = new() { ImageSize = new Size(20, 14), ColorDepth = ColorDepth.Depth32Bit };
    private readonly Dictionary<string, int> _flagIndex = new(StringComparer.OrdinalIgnoreCase);
    private int _flagPlaceholder = -1;

    /// <summary>取地区对应的图标索引（按需绘制并缓存；无旗帜时返回占位图）</summary>
    private int FlagImageIndex(string? region)
    {
        var code = (region ?? "").Trim().ToUpperInvariant();
        if (code.Length == 0 || code == "?" || !RegionFlags.Has(code))
        {
            if (_flagPlaceholder < 0)
            {
                var blank = new Bitmap(20, 14);
                using (var g = Graphics.FromImage(blank)) g.Clear(Color.Transparent);
                _flagPlaceholder = _flagIcons.Images.Count;
                _flagIcons.Images.Add(blank);
            }
            return _flagPlaceholder;
        }

        if (_flagIndex.TryGetValue(code, out var idx)) return idx;
        var bmp = RegionFlags.Get(code, 20, 14);
        if (bmp == null) return FlagImageIndex("");
        idx = _flagIcons.Images.Count;
        _flagIcons.Images.Add(bmp);
        _flagIndex[code] = idx;
        return idx;
    }
    private ScrollableListView _lstNodes = null!;
    private Button _btnStart = null!;
    private Label _lblTraffic = null!;
    private Button _btnTestReach = null!;
    private Button _btnTestTcp = null!;
    private Button _btnTestUdp = null!;
    private Label _lblStatus = null!;
    private ListView _lstSubs = null!;
    private readonly Dictionary<string, int> _subNodeCounts = new();
    private TextBox _txtNodeSearch = null!;
    private ComboBox _cmbNodeFilter = null!;
    /// <summary>TUN 协议栈选择（system/gvisor/mixed），改动在下次开始加速时生效</summary>
    /// <summary>GeoIP 库版本显示（构建日期 / 过期提示）</summary>
    private Label _lblGeoInfo = null!;
    private Button _btnUpdateGeo = null!;

    private bool _suppressNodeFilter;
    private NodeListDialog? _nodeDlg;
    private bool _syncingDialog;
    private Label _lblSubTraffic = null!;
    private ComboBox _cmbTrafficClear = null!;
    private bool _suppressTrafficClearUi;
    private System.Windows.Forms.Timer? _trafficClearTimer;
    /// <summary>汇总流量的特殊 key：手动节点的流量也统计到总计里</summary>
    private const string ManualTrafficKey = "__manual__";
    private bool _suppressSubCheck;
    private readonly string _subCachePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GameAccelerator", "subs-cache.json");
    private int _sortColumn = -1;       // -1 = 不排序（保持订阅顺序）
    private bool _sortAscending = true;
    private static readonly string[] NodeColNames = { "节点", "地区", "TCP连通", "真连接(自动)", "UDP(游戏)", "协议" };
    private TextBox _txtNewSub = null!;
    private ScrollableListView _lstHistory = null!;
    /// <summary>右键点在“加速记录”上的那一行（备注默认作用于它）</summary>
    private ListViewItem? _histRightItem;
    /// <summary>启动首次填充节点列表时不自动选中，改由加速记录第一行决定默认目标</summary>
    private bool _startupNodeSelectPending;
    /// <summary>启动时选中并聚焦“加速记录”第一行</summary>
    private bool _startupHistorySelectPending;
    /// <summary>右键点在“订阅列表”上的那一行（右键菜单的“更新此订阅”作用于它）</summary>
    private ListViewItem? _subRightItem;
    /// <summary>是否正在更新订阅（防止重复点击/并发拉取）</summary>
    private bool _updatingSubs;
    private CancellationTokenSource? _trafficCts;
    private long _sessionUp, _sessionDown;
    // 本次会话开始前该节点已有的累计值（累计 = 基线 + 本次），
    // 用于把“累计流量”和“本次流量”分开：旧实现只有一对字段，
    // 每次开始/切节点/停止都会把累计值覆盖成“本次值”。
    private long _sessionBaseUp, _sessionBaseDown;
    private int _sessionBaseDur;
    private DateTime _sessionStart;
    private string _sessionNode = "";
    /// <summary>正在测速的节点名（用于列表行高亮），空 = 没有在测</summary>
    private string _testingNodeName = "";
    private ListView _lstManualNodes = null!;

    // ---- 连接页 ----
    private ConnectionMonitor? _connMonitor;
    private TabControl? _tabs;
    private ListView _lstConnections = null!;
    private TextBox _txtConnSearch = null!;
    private ComboBox _cmbConnRoute = null!;
    private ComboBox _cmbConnState = null!;
    private ComboBox _cmbConnProto = null!;
    private CheckBox _chkConnFgOnly = null!;
    private CheckBox _chkConnFgTop = null!;
    private Label _lblConnInfo = null!;
    private System.Windows.Forms.Timer? _connTimer;
    private bool _connBusy;
    private int _connSaveTick;
    private int _connSortColumn = -1;
    private bool _connSortAscending = true;
    private static readonly string[] ConnColNames = { "程序", "目标", "协议", "走向", "规则", "流量", "时间", "状态" };

    public MainForm()
    {
        var root = AppContext.BaseDirectory;
        _mihomoConfigPath = Path.Combine(root, "mihomo-config.yaml");

        // 配置统一放到 %APPDATA%\GameAccelerator，避免多个 exe 副本各存一份导致订阅"消失"
        var cfgDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GameAccelerator");
        Directory.CreateDirectory(cfgDir);
        _cfgPath = Path.Combine(cfgDir, "config.json");

        // 首次运行：从 exe 同目录迁移旧配置
        if (!File.Exists(_cfgPath))
        {
            var legacy = Path.Combine(root, "config.json");
            if (File.Exists(legacy))
            {
                try { File.Copy(legacy, _cfgPath); } catch { }
            }
        }

        // 清理上次被强杀留下的内核
        try { NodeProbe.KillStaleKernels(Path.Combine(root, "bin", "mihomo.exe")); } catch { }

        InitializeComponent();
        LoadAppIcon();
        LoadConfig();
        LoadData();
        StartConnectionMonitor();
    }

    /// <summary>
    /// 窗口显示后预热节点页，消除首次切换的卡顿。
    ///
    /// 实测结论（这 580ms 到底是什么）：
    ///   · 不是字体（16 次 new Font 只要 4ms）
    ///   · 不是 ImageList（移除后仍 586ms）
    ///   · 不是双缓冲（已开仍卡）
    ///   · 是一次性初始化：第二次就降到 15ms
    ///
    /// 位置选择（实测对比）：
    ///   · 构造函数里预热 → 无效（窗口还没句柄，不会真正初始化）
    ///   · 切页时付 → 用户已经点了，感知“卡 600ms”
    ///   · Show() 之后付 → 只要 118ms，且窗口已出现、用户还在看界面
    /// 所以放在 OnShown 的 BeginInvoke 里（首帧画完之后），
    /// Show() 本身仍 60ms（窗口秒开），切页降到 15ms。
    /// </summary>
    protected override void OnShown(EventArgs e)
    {
        // 先同步预热，再让基类完成“显示”收尾：
        // 这样用户看到窗口时一切已就绪，而不是窗口出现后再卡一下。
        // Show() 会因此从 60ms 变成 ~700ms，但那是“窗口还没出现”的等待，
        // 比“窗口出现了、点节点页卡 600ms”体验好得多。
        WarmNodePage();
        base.OnShown(e);
        // 启动后把焦点放在加速记录第一行（默认加速目标）
        try
        {
            if (_lstHistory != null && !_lstHistory.IsDisposed &&
                _lstHistory.SelectedItems.Count > 0 &&
                _lstHistory.SelectedItems[0].Tag is AccelRecord)
            {
                _lstHistory.Focus();
            }
        }
        catch { }
    }

    /// <summary>从嵌入资源加载窗口图标</summary>
    private void LoadAppIcon()
    {
        try
        {
            using var s = typeof(MainForm).Assembly.GetManifestResourceStream("GameAccelerator.app.ico");
            if (s != null) Icon = new Icon(s);
        }
        catch { /* 图标加载失败不影响使用 */ }
    }

    private void InitializeComponent()
    {
        Text = "🎮 无界游戏加速器";
        Size = new Size(700, 730);
        StartPosition = FormStartPosition.CenterScreen;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;

        // ---- 标题 ----
        var title = new Label
        {
            Text = "🎮 无界游戏加速器",
            Font = new Font("Microsoft YaHei", 14, FontStyle.Bold),
            Dock = DockStyle.Top, Height = 48, TextAlign = ContentAlignment.MiddleCenter
        };
        // ---- TabControl ----
        var tabs = new TabControl { Dock = DockStyle.Fill };
        _tabs = tabs;
        // 双缓冲：切换 Tab 时避免先画白底再画内容（部分显卡/DPI 下表现为“卡一下才出来”）
        EnableDoubleBuffer(tabs);
        // 切到连接页时立即刷新一次（不用等定时器）
        tabs.SelectedIndexChanged += (_, _) => { if (tabs.SelectedIndex == 2) RefreshConnectionList(); };
        // 预热已在构造函数末尾完成（窗口 Show 之前），这里不再需要额外时机。
        // 鼠标进入仅作为兵家保障（若构造时因故未成功，用户移向 Tab 时补一次）。
        tabs.MouseEnter += (_, _) => WarmNodePage();

        // ===== Tab1: 加速 =====
        var tabMain = new TabPage("⚡ 加速");
        tabs.TabPages.Add(tabMain);

        var grpItems = new GroupBox { Text = " 选择加速项目 ", Dock = DockStyle.Top, Height = 145, Padding = new Padding(8) };
        _lstItems = new ListView
        {
            Dock = DockStyle.Fill, Font = new Font("Microsoft YaHei", 9),
            View = View.Details, CheckBoxes = true, FullRowSelect = true,
            SmallImageList = _imgList, MultiSelect = false
        };
        _lstItems.Columns.Add("项目", 300);
        _lstItems.Columns.Add("规则", 80);
        _lstItems.ItemCheck += LstItems_ItemCheck;
        _lstItems.DoubleClick += (_, _) => BtnEditGame_Click(null, EventArgs.Empty);   // 双击直接编辑
        _lstItems.AllowDrop = true;                                                  // 支持拖动排序
        _lstItems.ItemDrag += LstItems_ItemDrag;
        _lstItems.DragEnter += (_, e) => e.Effect = DragDropEffects.Move;
        _lstItems.DragOver += (_, e) => e.Effect = DragDropEffects.Move;
        _lstItems.DragDrop += LstItems_DragDrop;
        _lstItems.MouseUp += LstItems_MouseUp;   // 右键先选中该行
        grpItems.Controls.Add(_lstItems);

        var itemBtns = new Panel { Dock = DockStyle.Top, Height = 40, Padding = new Padding(8) };
        var btnAddGame = new Button { Text = "+ 添加游戏/服务", Size = new Size(130, 28), Location = new Point(8, 6) };
        btnAddGame.Click += BtnAddGame_Click;
        var btnRefreshRules = new Button { Text = "刷新规则数", Size = new Size(100, 28), Location = new Point(146, 6) };
        btnRefreshRules.Click += (_, _) => _ = ShowRuleCountsAsync();
        itemBtns.Controls.AddRange(new Control[] { btnAddGame, btnRefreshRules });

        var grpNode = new GroupBox { Text = " 节点列表（可多选删除，单击选中用于加速） ", Dock = DockStyle.Top, Height = 145, Padding = new Padding(8) };
        _lstNodes = new ScrollableListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = true,
            HideSelection = false,
            Font = new Font("Microsoft YaHei", 9)
        };
        _lstNodes.SmallImageList = _flagIcons;   // 行首图标位 = 地区旗帜（矢量绘制）
        _lstNodes.Columns.Add("节点", 240);
        _lstNodes.Columns.Add("地区", NodeInfo.RegionColumnWidth);
        _lstNodes.Columns.Add("TCP连通", 85);
        _lstNodes.Columns.Add("HTTP(真连接)", 105);
        _lstNodes.Columns.Add("UDP(游戏)", 90);
        _lstNodes.Columns.Add("协议", 70);
        _lstNodes.ShowItemToolTips = true;   // UDP 列悬停可看具体原因
        _lstNodes.SelectedIndexChanged += LstNodes_SelectedIndexChanged;
        _lstNodes.MouseClick += LstNodes_MouseClick;   // 点空白 = 取消选中，按钮回到「停止加速」
        _lstNodes.ColumnClick += LstNodes_ColumnClick;
        _lstNodes.DoubleClick += (_, _) => StartFromNodeListAsync();   // 双击节点直接加速/切换
        grpNode.Controls.Add(_lstNodes);

        var nodeBtns = new Panel { Dock = DockStyle.Top, Height = 40, Padding = new Padding(8) };
        // 三个测速按钮（顺序：TCP连通 → 真连接 → UDP）：左键只测选中节点，右键测全部；测试中单击 = 停止
        _btnTestReach = new Button { Text = "TCP 连通", Size = new Size(92, 28), Location = new Point(8, 6) };
        _btnTestReach.Click += (_, _) => _ = RunTcpReachTestAsync(all: false);
        _btnTestReach.MouseUp += (_, e) => { if (e.Button == MouseButtons.Right) _ = RunTcpReachTestAsync(all: true); };

        _btnTestTcp = new Button { Text = "真连接测速", Size = new Size(96, 28), Location = new Point(104, 6) };
        _btnTestTcp.Click += (_, _) => _ = RunTcpSpeedTestAsync(all: false);
        _btnTestTcp.MouseUp += (_, e) => { if (e.Button == MouseButtons.Right) _ = RunTcpSpeedTestAsync(all: true); };

        _btnTestUdp = new Button { Text = "UDP 测速", Size = new Size(90, 28), Location = new Point(204, 6) };
        _btnTestUdp.Click += (_, _) => _ = RunUdpSpeedTestAsync(all: false);
        _btnTestUdp.MouseUp += (_, e) => { if (e.Button == MouseButtons.Right) _ = RunUdpSpeedTestAsync(all: true); };

        var btnAutoSelect = new Button { Text = "自动选最快", Size = new Size(100, 28), Location = new Point(298, 6) };
        btnAutoSelect.Click += BtnAutoSelect_Click;
        var btnDelNodes = new Button { Text = "删除选中节点", Size = new Size(110, 28), Location = new Point(402, 6) };
        btnDelNodes.Click += BtnDeleteNodes_Click;

        nodeBtns.Controls.AddRange(new Control[] { _btnTestReach, _btnTestTcp, _btnTestUdp, btnAutoSelect, btnDelNodes });

        var btnTip = new ToolTip();
        foreach (var b in new[] { _btnTestReach, _btnTestTcp, _btnTestUdp })
            btnTip.SetToolTip(b, "左键：只测当前选中的节点\n右键：测当前列表显示的节点（受搜索/订阅筛选影响）\n测试中单击：停止");

        // ---- 节点工具栏：搜索 + 按订阅过滤 + 放大查看 ----
        var nodeTools = new Panel { Dock = DockStyle.Top, Height = 36, Padding = new Padding(8) };
        var lblNodeSearch = new Label { Text = "搜索:", Location = new Point(8, 9), Size = new Size(40, 20), Font = new Font("Microsoft YaHei", 9) };
        _txtNodeSearch = new TextBox
        {
            Location = new Point(50, 6), Size = new Size(160, 26),
            Font = new Font("Microsoft YaHei", 9), PlaceholderText = "节点名 / 地区 / 协议"
        };
        _txtNodeSearch.TextChanged += (_, _) => { if (!_suppressNodeFilter) RefreshNodeCombo(); };
        var lblNodeFilter = new Label { Text = "订阅:", Location = new Point(218, 9), Size = new Size(40, 20), Font = new Font("Microsoft YaHei", 9) };
        _cmbNodeFilter = new ComboBox
        {
            Location = new Point(258, 6), Size = new Size(150, 26),
            DropDownStyle = ComboBoxStyle.DropDownList, Font = new Font("Microsoft YaHei", 9)
        };
        _cmbNodeFilter.SelectedIndexChanged += (_, _) => { if (!_suppressNodeFilter) RefreshNodeCombo(); };
        var btnBigNodeList = new Button { Text = "🔍 放大查看", Size = new Size(100, 26), Location = new Point(416, 6) };
        btnBigNodeList.Click += BtnOpenBigNodeList_Click;

        nodeTools.Controls.AddRange(new Control[] { lblNodeSearch, _txtNodeSearch, lblNodeFilter, _cmbNodeFilter, btnBigNodeList });

        // ---- 加速记录（加速页底部）----
        var grpHistory = new GroupBox { Text = " 加速记录（双击直接加速指定节点，右键删除，可框选多条） ", Dock = DockStyle.Top, Height = 145, Padding = new Padding(8) };
        _lstHistory = new ScrollableListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            HideSelection = false,
            Font = new Font("Microsoft YaHei", 9)
        };
        _lstHistory.SmallImageList = _flagIcons;   // 行首图标位 = 地区旗帜（与节点列表共用图标集）
        // 列结构：节点 / 时长·流量（本次会话） / 总时长·总流量（累计） / 备注
        // 时长和流量合在同一栏，用紧凑格式（2h15m 1.2M/3.4M）。
        // 列宽按实测最宽文本分配：时长/流量栏最宽 141px，故给 165px 留余量；
        // 窗口宽 700（可用 ~660px），四列合计 650px。
        _lstHistory.Columns.Add("节点", 190);
        _lstHistory.Columns.Add("时长 / 流量", 165);
        _lstHistory.Columns.Add("总时长 / 总流量", 165);
        _lstHistory.Columns.Add("备注", 130);
        _lstHistory.DoubleClick += (_, _) => StartFromHistoryAsync();
        _lstHistory.SelectedIndexChanged += LstHistory_SelectedIndexChanged;
        _lstHistory.MouseUp += (_, e) =>
        {
            if (e.Button == MouseButtons.Right) _histRightItem = _lstHistory.GetItemAt(e.X, e.Y);
        };
        var histMenu = new ContextMenuStrip();
        histMenu.Items.Add("📌 置顶 / 取消置顶", null, (_, _) => TogglePinHistory());
        histMenu.Items.Add("✏ 编辑备注", null, (_, _) => EditHistoryNote());
        histMenu.Items.Add(new ToolStripSeparator());
        histMenu.Items.Add("🗑 删除选中的记录", null, (_, _) => BtnDelHistory_Click(null, EventArgs.Empty));
        _lstHistory.ContextMenuStrip = histMenu;
        grpHistory.Controls.Add(_lstHistory);

        // Dock 布局规则：后添加的控件先占位，所以这里按“自下而上”的顺序添加
        tabMain.Controls.AddRange(new Control[] { grpHistory, nodeBtns, grpNode, nodeTools, itemBtns, grpItems });

        // ===== Tab2: 节点管理 =====
        var tabNodes = new TabPage("🌐 节点");
        tabs.TabPages.Add(tabNodes);

        var grpSub = new GroupBox { Text = " 机场订阅（双击可复制原始链接，清空时间仅影响累计流量） ", Dock = DockStyle.Top, Height = 207, Padding = new Padding(8) };
        _lstSubs = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, CheckBoxes = true, ShowItemToolTips = true, Font = new Font("Microsoft YaHei", 9) };
        _lstSubs.Columns.Add("订阅", 240);
        _lstSubs.Columns.Add("节点数", 55);
        _lstSubs.Columns.Add("状态", 55);
        // 与手动节点 / 加速记录同名字、同格式：整个订阅下所有节点消耗的时长与流量
        _lstSubs.Columns.Add("总时长 / 总流量", 165);
        EnableDoubleBuffer(_lstSubs);   // 切 Tab 时避免白底闪烁/内容晚一拍
        _lstSubs.ItemChecked += LstSubs_ItemChecked;
        _lstSubs.MouseDoubleClick += (_, _) => CopySelectedSub();
        // 右键：更新此订阅 / 编辑备注 / 复制原始链接 / 删除
        var subMenu = new ContextMenuStrip();
        subMenu.Items.Add("🔄 更新此订阅", null, (_, _) => UpdateRightClickedSubAsync());
        subMenu.Items.Add("✏ 编辑备注", null, (_, _) => EditSubNote());
        subMenu.Items.Add("📋 复制原始链接", null, (_, _) => CopySelectedSub());
        subMenu.Items.Add(new ToolStripSeparator());
        subMenu.Items.Add("🗑 删除选中订阅", null, (_, _) => BtnDelSub_Click(null, EventArgs.Empty));
        _lstSubs.ContextMenuStrip = subMenu;
        _lstSubs.MouseUp += (_, e) =>
        {
            if (e.Button != MouseButtons.Right) return;
            var hit = _lstSubs.GetItemAt(e.X, e.Y);
            if (hit == null) { _subRightItem = null; return; }
            _subRightItem = hit;
            _lstSubs.SelectedItems.Clear();
            hit.Selected = true;
        };
        grpSub.Controls.Add(_lstSubs);

        var subBtns = new Panel { Dock = DockStyle.Top, Height = 74, Padding = new Padding(8) };
        var lblNewSub = new Label { Text = "添加订阅:", Location = new Point(8, 10), Size = new Size(70, 22), Font = new Font("Microsoft YaHei", 9) };
        _txtNewSub = new TextBox { Location = new Point(80, 6), Size = new Size(300, 26), Font = new Font("Consolas", 9), PlaceholderText = "粘贴订阅链接（Clash / base64 / Xray）" };
        var btnAddSub = new Button { Text = "添加", Size = new Size(70, 28), Location = new Point(386, 5) };
        btnAddSub.Click += BtnAddSub_Click;
        // 累计流量总计（含手动节点，清空加速记录也不影响这里）
        _lblSubTraffic = new Label
        {
            Text = "合计 ↑ 0 B  ↓ 0 B",
            Location = new Point(462, 10), Size = new Size(176, 20),
            Font = new Font("Consolas", 8), ForeColor = Color.FromArgb(70, 70, 70)
        };
        var btnDelSub = new Button { Text = "删除订阅", Size = new Size(110, 28), Location = new Point(8, 40) };
        btnDelSub.Click += BtnDelSub_Click;
        var btnRefreshSub = new Button { Text = "更新选中订阅", Size = new Size(110, 28), Location = new Point(124, 40) };
        btnRefreshSub.Click += BtnRefreshSub_Click;
        var btnClearTraffic = new Button { Text = "清空流量", Size = new Size(110, 28), Location = new Point(240, 40) };
        btnClearTraffic.Click += BtnClearTraffic_Click;
        var lblAutoClear = new Label { Text = "自动清空:", Location = new Point(358, 46), Size = new Size(60, 20), Font = new Font("Microsoft YaHei", 9) };
        _cmbTrafficClear = new ComboBox
        {
            Location = new Point(418, 42), Size = new Size(96, 26),
            DropDownStyle = ComboBoxStyle.DropDownList, Font = new Font("Microsoft YaHei", 9)
        };
        _cmbTrafficClear.Items.AddRange(new object[] { "不自动", "每天", "每周", "每月" });
        _suppressTrafficClearUi = true;
        _cmbTrafficClear.SelectedIndex = 0;
        _suppressTrafficClearUi = false;
        _cmbTrafficClear.SelectedIndexChanged += CmbTrafficClear_Changed;
        subBtns.Controls.AddRange(new Control[] { lblNewSub, _txtNewSub, btnAddSub, _lblSubTraffic, btnDelSub, btnRefreshSub, btnClearTraffic, lblAutoClear, _cmbTrafficClear });

        var grpManual = new GroupBox { Text = " 手动节点（双击复制原始链接） ", Dock = DockStyle.Fill, Padding = new Padding(8) };
        _lstManualNodes = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            SmallImageList = _flagIcons,   // 行首图标位 = 地区旗帜（矢量绘制）
            Font = new Font("Microsoft YaHei", 9)
        };
        _lstManualNodes.Columns.Add("节点", 210);
        _lstManualNodes.Columns.Add("地区", NodeInfo.RegionColumnWidth);
        _lstManualNodes.Columns.Add("类型", 60);
        // 与加速记录的“总时长 / 总流量”同名字、同格式（同一份数据源，不会清空）
        _lstManualNodes.Columns.Add("总时长 / 总流量", 165);
        EnableDoubleBuffer(_lstManualNodes);   // 同上
        _lstManualNodes.DoubleClick += (_, _) => CopySelectedManualNode();
        _lstManualNodes.MouseUp += LstManualNodes_MouseUp;
        grpManual.Controls.Add(_lstManualNodes);

        var manualBtns = new Panel { Dock = DockStyle.Bottom, Height = 40, Padding = new Padding(8) };
        var btnPasteNode = new Button { Text = "+ 粘贴链接", Size = new Size(100, 28), Location = new Point(8, 6) };
        btnPasteNode.Click += BtnAddNode_Click;
        var btnManualNode = new Button { Text = "+ 手动填写", Size = new Size(100, 28), Location = new Point(116, 6) };
        btnManualNode.Click += BtnManualNode_Click;
        var btnImportConf = new Button { Text = "📄 导入 .conf", Size = new Size(110, 28), Location = new Point(224, 6) };
        btnImportConf.Click += BtnImportWgConf_Click;
        // GeoIP 库版本（挂在节点页，不占加速页任何高度）
        _lblGeoInfo = new Label
        {
            Location = new Point(342, 12), Size = new Size(230, 20),
            Font = new Font("Microsoft YaHei", 9),
            ForeColor = Color.FromArgb(90, 90, 90),
            Text = "GeoIP 库: 读取中…"
        };
        _btnUpdateGeo = new Button { Text = "更新", Size = new Size(56, 24), Location = new Point(576, 9) };
        _btnUpdateGeo.Click += async (_, _) => await UpdateGeoIpAsync();
        var geoTip = new ToolTip();
        geoTip.SetToolTip(_lblGeoInfo,
            "geoip.metadb 的构建日期，用于 GEOIP,CN 国内直连判断。\n" +
            "超过 180 天会提示更新（IP 段会逐渐变化）。\n\n" +
            "更新方法：下载最新 geoip.metadb，覆盖程序目录下的同名文件。");
        manualBtns.Controls.AddRange(new Control[] { btnPasteNode, btnManualNode, btnImportConf, _lblGeoInfo, _btnUpdateGeo });

        // 同上：Fill 的控件必须最先添加（最后占位），否则会把 Top 控件挤没
        tabNodes.Controls.AddRange(new Control[] { grpManual, manualBtns, subBtns, grpSub });

        // ===== Tab3: 连接（查看所有程序/网页连接走了代理还是直连） =====
        var tabConn = new TabPage("🔗 连接");
        tabs.TabPages.Add(tabConn);

        var connTools = new Panel { Dock = DockStyle.Top, Height = 74, Padding = new Padding(8) };
        var lblConnSearch = new Label { Text = "搜索:", Location = new Point(8, 9), Size = new Size(40, 20), Font = new Font("Microsoft YaHei", 9) };
        _txtConnSearch = new TextBox
        {
            Location = new Point(50, 6), Size = new Size(150, 26),
            Font = new Font("Microsoft YaHei", 9), PlaceholderText = "程序 / 域名 / IP / 节点 / 规则"
        };
        _txtConnSearch.TextChanged += (_, _) => RefreshConnectionList(preserveScroll: false);
        var lblConnRoute = new Label { Text = "走向:", Location = new Point(208, 9), Size = new Size(40, 20), Font = new Font("Microsoft YaHei", 9) };
        _cmbConnRoute = new ComboBox
        {
            Location = new Point(248, 6), Size = new Size(78, 26),
            DropDownStyle = ComboBoxStyle.DropDownList, Font = new Font("Microsoft YaHei", 9)
        };
        _cmbConnRoute.Items.AddRange(new object[] { "全部", "代理", "直连" });
        _cmbConnRoute.SelectedIndex = 0;
        _cmbConnRoute.SelectedIndexChanged += (_, _) => RefreshConnectionList(preserveScroll: false);
        var lblConnState = new Label { Text = "状态:", Location = new Point(334, 9), Size = new Size(40, 20), Font = new Font("Microsoft YaHei", 9) };
        _cmbConnState = new ComboBox
        {
            Location = new Point(374, 6), Size = new Size(78, 26),
            DropDownStyle = ComboBoxStyle.DropDownList, Font = new Font("Microsoft YaHei", 9)
        };
        _cmbConnState.Items.AddRange(new object[] { "全部", "活动中", "已断开" });
        _cmbConnState.SelectedIndex = 0;
        _cmbConnState.SelectedIndexChanged += (_, _) => RefreshConnectionList(preserveScroll: false);
        var lblConnProto = new Label { Text = "协议:", Location = new Point(460, 9), Size = new Size(40, 20), Font = new Font("Microsoft YaHei", 9) };
        _cmbConnProto = new ComboBox
        {
            Location = new Point(500, 6), Size = new Size(70, 26),
            DropDownStyle = ComboBoxStyle.DropDownList, Font = new Font("Microsoft YaHei", 9)
        };
        _cmbConnProto.Items.AddRange(new object[] { "全部", "TCP", "UDP" });
        _cmbConnProto.SelectedIndex = 0;
        _cmbConnProto.SelectedIndexChanged += (_, _) => RefreshConnectionList(preserveScroll: false);

        _chkConnFgOnly = new CheckBox { Text = "仅前台程序", Location = new Point(8, 44), Size = new Size(92, 22), Font = new Font("Microsoft YaHei", 9) };
        _chkConnFgOnly.CheckedChanged += (_, _) => RefreshConnectionList(preserveScroll: false);
        _chkConnFgTop = new CheckBox { Text = "前台程序置顶", Location = new Point(104, 44), Size = new Size(110, 22), Font = new Font("Microsoft YaHei", 9) };
        _chkConnFgTop.CheckedChanged += (_, _) => RefreshConnectionList(preserveScroll: false);
        var btnConnRefresh = new Button { Text = "刷新", Size = new Size(56, 28), Location = new Point(220, 40) };
        btnConnRefresh.Click += (_, _) => _ = PollConnectionsNowAsync();
        var btnConnClear = new Button { Text = "清空历史", Size = new Size(76, 28), Location = new Point(282, 40) };
        btnConnClear.Click += BtnClearConnHistory_Click;
        _lblConnInfo = new Label
        {
            Location = new Point(366, 45), Size = new Size(300, 22),
            Font = new Font("Microsoft YaHei", 9), ForeColor = Color.FromArgb(90, 90, 90)
        };

        connTools.Controls.AddRange(new Control[]
        {
            lblConnSearch, _txtConnSearch, lblConnRoute, _cmbConnRoute, lblConnState, _cmbConnState,
            lblConnProto, _cmbConnProto, _chkConnFgOnly, _chkConnFgTop,
            btnConnRefresh, btnConnClear, _lblConnInfo
        });

        _lstConnections = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            ShowItemToolTips = true,
            Font = new Font("Microsoft YaHei", 9)
        };
        _lstConnections.Columns.Add("程序", 100);
        _lstConnections.Columns.Add("目标", 170);
        _lstConnections.Columns.Add("协议", 42);
        _lstConnections.Columns.Add("走向", 95);
        _lstConnections.Columns.Add("规则", 78);
        _lstConnections.Columns.Add("流量", 72);
        _lstConnections.Columns.Add("时间", 62);
        _lstConnections.Columns.Add("状态", 55);
        EnableDoubleBuffer(_lstConnections);
        _lstConnections.ColumnClick += LstConnections_ColumnClick;
        _lstConnections.MouseUp += LstConnections_MouseUp;

        tabConn.Controls.AddRange(new Control[] { _lstConnections, connTools });

        // ---- 底部状态 + 启动按钮 ----
        var bottom = new Panel { Dock = DockStyle.Bottom, Height = 90, Padding = new Padding(12) };
        // 宽度必须够：状态行会拼上“节点 N 个 · 已勾选 M 项 · 测速于 …”，
        // 原来 500px 装不下（10pt 中文约 13px/字），末尾会被静默截断。
        _lblStatus = new Label { Text = "状态: 未连接", Location = new Point(12, 8), Size = new Size(660, 24), Font = new Font("Microsoft YaHei", 10) };
        _btnStart = new Button
        {
            Text = "🚀 开始加速",
            Size = new Size(200, 46),
            Location = new Point(12, 36),
            Font = new Font("Microsoft YaHei", 12, FontStyle.Bold),
            BackColor = Color.FromArgb(40, 167, 69), ForeColor = Color.White, FlatStyle = FlatStyle.Flat
        };
        _btnStart.Click += BtnStart_Click;
        _lblTraffic = new Label
        {
            Text = "未加速",
            Location = new Point(224, 34), Size = new Size(310, 44),
            Font = new Font("Consolas", 9),
            ForeColor = Color.FromArgb(90, 90, 90)
        };
        var btnSave = new Button { Text = "保存配置", Size = new Size(100, 32), Location = new Point(540, 42) };
        btnSave.Click += (_, _) => { SaveConfig(); MessageBox.Show("配置已保存"); };
        bottom.Controls.AddRange(new Control[] { _lblStatus, _btnStart, _lblTraffic, btnSave });

        // 主窗口：Fill 的 tabs 先添加，最后才占位（填充剩余区域）
        Controls.AddRange(new Control[] { tabs, title, bottom });
    }

    private void LoadConfig()
    {
        try
        {
            if (File.Exists(_cfgPath))
                _cfg = System.Text.Json.JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(_cfgPath),
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new AppConfig();
        }
        catch { _cfg = new AppConfig(); }
    }

    /// <summary>把界面上的勾选状态同步回 _cfg（不写文件）</summary>
    private void SyncSelectedItemsFromUi()
    {
        if (_lstItems == null) return;
        _cfg.SelectedItems = _lstItems.Items.Cast<ListViewItem>()
            .Where(x => x.Checked).Select(x => x.Tag?.ToString() ?? "").Where(k => k.Length > 0).ToList();
    }

    private void SaveConfig()
    {
        SyncSelectedItemsFromUi();
        _cfg.SelectedNode = CurrentNode?.Name ?? "";
        _cfg.SortColumn = _sortColumn;          // 记住排序方式，下次打开保持一致
        _cfg.SortAscending = _sortAscending;
        // 订阅节点数也存下来：重启后直接显示，不必联网重拉
        _cfg.SubNodeCounts = new Dictionary<string, int>(_subNodeCounts);
        File.WriteAllText(_cfgPath, System.Text.Json.JsonSerializer.Serialize(_cfg,
            new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
    }

    private void LoadData(bool reloadNodes = true)
    {
        // 已有列表时先保住当前勾选（如添加新游戏后重建列表，不丢正在加速的勾选）
        if (_lstItems.Items.Count > 0) SyncSelectedItemsFromUi();

        // 恢复上次的排序方式（列索引超范围则不排序）
        _sortColumn = (_cfg.SortColumn >= 0 && _cfg.SortColumn < NodeColNames.Length) ? _cfg.SortColumn : -1;
        _sortAscending = _cfg.SortAscending;

        _items = RulesCatalog.Load();

        // 配置已在 LoadConfig() 中加载，此处才能回填订阅/手动节点
        // 旧版加速记录（只有节点名）迁移到新结构
        if (_cfg.AccelRecords.Count == 0 && _cfg.AccelHistory.Count > 0)
        {
            foreach (var name in _cfg.AccelHistory)
                _cfg.AccelRecords.Add(new AccelRecord { NodeName = name, StartTime = DateTime.Now });
            _cfg.AccelHistory.Clear();
            SaveConfig();
        }

        // 默认加速目标：加速记录里显示的第一个（置顶优先，再按开始时间），
        // 而不是节点列表第一项；记录为空时退回上次加速节点。
        if (reloadNodes)
        {
            var preferred = DefaultStartNodeName(mustExistInNodes: false);
            if (!string.IsNullOrEmpty(preferred)) _cfg.SelectedNode = preferred;
            _startupNodeSelectPending = true;
            _startupHistorySelectPending = true;
        }

        // 恢复上次保存的订阅节点数（重启后订阅列表直接显示 x 个，不需要联网）
        if (_cfg.SubNodeCounts.Count > 0)
            foreach (var kv in _cfg.SubNodeCounts)
                if (!_subNodeCounts.ContainsKey(kv.Key)) _subNodeCounts[kv.Key] = kv.Value;

        RefreshGeoIpInfo();

        // 恢复“自动清空流量”设置（不触发变更事件）
        if (_cmbTrafficClear != null)
        {
            _suppressTrafficClearUi = true;
            _cmbTrafficClear.SelectedIndex = _cfg.TrafficAutoClear switch
            {
                "daily" => 1,
                "weekly" => 2,
                "monthly" => 3,
                _ => 0
            };
            _suppressTrafficClearUi = false;
        }

        RefreshSubList();
        RefreshManualList();
        BuildImageList();
        _suppressItemCheck = true;
        try
        {
            _lstItems.Items.Clear();
            for (int i = 0; i < _items.Count; i++)
            {
                var item = _items[i];
                // 只保留 ImageList 里的图标（自定义图片或 emoji 渲染），文本里不再重复放 emoji
                var lvi = new ListViewItem(item.Name)
                {
                    ImageIndex = i,
                    Checked = _cfg.SelectedItems.Contains(item.Key),
                    Tag = item.Key
                };
                lvi.SubItems.Add("");
                _lstItems.Items.Add(lvi);
            }
        }
        finally { _suppressItemCheck = false; }

        // 启动时只用本地缓存重建节点列表，绝不自动联网（机场订阅有每日次数限制）
        if (reloadNodes && _mihomo?.IsRunning != true)
            _ = ReloadNodesAsync(useCacheOnly: true);
        _ = ShowRuleCountsAsync();

        // 自动清空流量：启动时检查一次，之后每分钟查一次（周期由【自动清空】下拉框决定）
        ApplyTrafficAutoClear();
        if (_trafficClearTimer == null)
        {
            _trafficClearTimer = new System.Windows.Forms.Timer { Interval = 60_000 };
            _trafficClearTimer.Tick += (_, _) => ApplyTrafficAutoClear();
            _trafficClearTimer.Start();
        }
    }

    /// <summary>
    /// 只用本地缓存重建节点列表：不联网、不测速。
    /// 勾选/取消订阅、删除订阅或手动节点后调用，列表立刻更新且不消耗机场订阅次数。
    /// </summary>
    private void RebuildNodesFromCache()
    {
        _nodes.Clear();

        // 手动节点
        foreach (var link in _cfg.ManualNodes)
        {
            var node = NodeParser.Parse(link);
            if (node != null)
            {
                _nodes.Add(node);
                _cfg.NodeSubMap[node.Name] = "";
            }
        }

        // 只加载启用（勾选）且有本地缓存的订阅
        var cache = LoadSubCache();
        foreach (var url in _cfg.SubscriptionUrls)
        {
            if (string.IsNullOrWhiteSpace(url) || _cfg.DisabledSubs.Contains(url)) continue;
            if (!cache.TryGetValue(url, out var content) || string.IsNullOrEmpty(content)) continue;
            var (parsed, _) = SubscriptionParser.Parse(content);
            _subNodeCounts[url] = parsed.Count;
            foreach (var n in parsed) _cfg.NodeSubMap[n.Name] = url;
            _nodes.AddRange(parsed);
        }

        // 修复/清理历史数据：旧版改名遗留的记录先尝试改名迁移，真匹配不上的才删。
        ReconcileHistoryData();

        RestoreCachedTestResults();

        // 先校正订阅过滤下拉（订阅可能刚被删/改名），再按新过滤刷新列表
        RefreshSubList();
        if (_sortColumn >= 0) ApplySort();
        else RefreshNodeCombo();
        SaveConfig();   // 节点→订阅映射也要落盘，重启后流量才能正确归到订阅
    }

    /// <summary>
    /// 对齐历史数据与当前节点列表：
    ///   · 旧版改名遗留的记录 → 改名迁移（保留时长/流量）
    ///   · 真正已不存在的节点 → 删除记录
    ///   · 订阅总时长 → 从记录反推（DurationSeconds 是后加字段，历史数据里是 0）
    /// 节点列表构建完成后调用。
    /// </summary>
    private void ReconcileHistoryData()
    {
        _cfg.ReconcileRecords(_nodes, out var migrated, out var purged);
        _cfg.SyncSubDurationFromRecords();

        if (migrated > 0 || purged > 0)
        {
            SaveConfig();
            RefreshBaseStatus();
        }
    }

    /// <summary>从 config.json 恢复上次的测速结果（启动/重建列表时不用重新测）</summary>
    private void RestoreCachedTestResults()
    {
        foreach (var n in _nodes)
        {
            if (_cfg.TcpDelays.TryGetValue(n.Name, out var t)) { n.Tested = true; n.DelayMs = t; }
            if (_cfg.UdpDelays.TryGetValue(n.Name, out var u)) { n.UdpTested = true; n.UdpDelayMs = u; }
            if (_cfg.ReachDelays.TryGetValue(n.Name, out var rc)) { n.ReachTested = true; n.ReachMs = rc; }
            // 测法/抖动/丢包也恢复，否则重启后列表里只剩光秃秃的数字，看不出是怎么测的
            if (_cfg.DelayMethods.TryGetValue(n.Name, out var dm)) n.DelayMethod = dm;
            if (_cfg.DelayJitters.TryGetValue(n.Name, out var dj)) n.DelayJitterMs = dj;
            if (_cfg.UdpJitters.TryGetValue(n.Name, out var uj)) n.UdpJitterMs = uj;
            if (_cfg.UdpLosses.TryGetValue(n.Name, out var ul)) n.UdpLossPercent = ul;
            // 上次探测确认是自签证书的节点：恢复 skip-cert-verify，
            // 否则重启后会出现“测速能通、一加速又失败”的怪现象
            if (n.NeedsCertRelax && _cfg.SelfSignedNodes.Contains(n.Name)) n.RelaxCertVerify();
        }
    }

    /// <summary>加载每个加速项的图标（自定义图片优先，否则用 emoji 生成缩略图）</summary>
    private void BuildImageList()
    {
        _imgList.Images.Clear();
        foreach (var item in _items)
        {
            try
            {
                var imgPath = string.IsNullOrEmpty(item.ImageFile) ? "" : Path.Combine(RulesCatalog.ImagesDir, item.ImageFile);
                if (!string.IsNullOrEmpty(imgPath) && File.Exists(imgPath))
                {
                    using var src = Image.FromFile(imgPath);
                    _imgList.Images.Add(new Bitmap(src, new Size(32, 32)));
                }
                else
                {
                    _imgList.Images.Add(MakeEmojiImage(item.Icon));
                }
            }
            catch
            {
                _imgList.Images.Add(MakeEmojiImage(item.Icon));
            }
        }
    }

    /// <summary>把 emoji 画成 32x32 图标</summary>
    /// <summary>把 emoji 画成图标（尺寸与 ImageList 一致，否则 ListView 会错位）</summary>
    private static Bitmap MakeEmojiImage(string emoji, int size = 20)
    {
        var bmp = new Bitmap(size, size);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAlias;
        using var font = new Font("Segoe UI Emoji", size * 0.68f);
        using var brush = new SolidBrush(Color.Black);
        var sz = g.MeasureString(emoji, font);
        g.DrawString(emoji, font, brush, (size - sz.Width) / 2, (size - sz.Height) / 2);
        return bmp;
    }

    private async Task ShowRuleCountsAsync()
    {
        var items = _items.ToList();
        var counts = await Task.Run(() => items.Select(RulesCatalog.CountRules).ToArray());
        for (int i = 0; i < counts.Length && i < _lstItems.Items.Count; i++)
            _lstItems.Items[i].SubItems[1].Text = RuleCountText(items[i], counts[i]);
    }

    private void ShowRuleCounts()
    {
        for (int i = 0; i < _items.Count && i < _lstItems.Items.Count; i++)
        {
            var n = RulesCatalog.CountRules(_items[i]);
            _lstItems.Items[i].SubItems[1].Text = RuleCountText(_items[i], n);
        }
    }

    /// <summary>加速项的“规则”列文本：模式型项目显示模式名</summary>
    private static string RuleCountText(AccelItem item, int count) => item.RouteMode switch
    {
        "global" => "全局",
        "bypass-cn" => "绕过CN",
        _ => $"{count} 条"
    };

    /// <summary>异步重建节点列表（订阅下载不阻塞 UI 线程）</summary>
    /// <summary>读取订阅内容本地缓存（订阅 URL → 原始内容）</summary>
    private Dictionary<string, string> LoadSubCache()
    {
        try
        {
            if (File.Exists(_subCachePath))
                return System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(
                    File.ReadAllText(_subCachePath)) ?? new();
        }
        catch { }
        return new();
    }

    private void SaveSubCache(Dictionary<string, string> cache)
    {
        try { File.WriteAllText(_subCachePath, System.Text.Json.JsonSerializer.Serialize(cache)); }
        catch { }
    }

    /// <param name="useCacheOnly">
    /// true = 只读本地缓存（启动时用，秒开）；false = 联网拉取并更新缓存（刷新按钮用）
    /// </param>
    private async Task ReloadNodesAsync(bool useCacheOnly = false)
    {
        _nodes.Clear();

        // 手动节点
        foreach (var link in _cfg.ManualNodes)
        {
            var node = NodeParser.Parse(link);
            if (node != null)
            {
                _nodes.Add(node);
                _cfg.NodeSubMap[node.Name] = "";
            }
        }

        // 只拉取启用（勾选）的订阅
        var urls = _cfg.SubscriptionUrls
            .Where(x => !string.IsNullOrWhiteSpace(x) && !_cfg.DisabledSubs.Contains(x))
            .ToList();

        if (urls.Count > 0)
        {
            var cache = LoadSubCache();
            // 先继承所有旧缓存，拉取成功再覆盖 —— 失败时不会把已有缓存冲掉
            var newCache = new Dictionary<string, string>(cache);

            // useCacheOnly = 只用本地缓存，绝不出网（启动/勾选/删除时用）
            // false = 用户主动点【刷新订阅节点】，才联网重拉一次
            var toFetch = useCacheOnly ? new List<string>() : urls.ToList();

            // 不需要重拉的订阅直接用本地缓存（秒开）
            foreach (var url in urls)
            {
                if (toFetch.Contains(url)) continue;
                if (!cache.TryGetValue(url, out var content)) continue;
                var (parsed, _) = SubscriptionParser.Parse(content);
                _subNodeCounts[url] = parsed.Count;
                foreach (var n in parsed) _cfg.NodeSubMap[n.Name] = url;
                _nodes.AddRange(parsed);
                newCache[url] = content;
            }

            if (toFetch.Count > 0)
            {
                RefreshBaseStatus();
                var tasks = toFetch.Select(async url =>
                {
                    try
                    {
                        var content = await _http.GetStringAsync(url).ConfigureAwait(false);
                        return (url, content);
                    }
                    catch
                    {
                        // 网络失败 → 用上次缓存，至少能显示
                        return (url, cache.TryGetValue(url, out var c) ? c : null);
                    }
                });
                var results = await Task.WhenAll(tasks);
                foreach (var (url, content) in results)
                {
                    if (string.IsNullOrEmpty(content)) continue;
                    var (parsed, _) = SubscriptionParser.Parse(content);
                    _subNodeCounts[url] = parsed.Count;
                    foreach (var n in parsed) _cfg.NodeSubMap[n.Name] = url;
                    _nodes.AddRange(parsed);
                    newCache[url] = content;
                }
            }
            SaveSubCache(newCache);
        }

        // 修复/清理历史数据：旧版改名遗留的记录先尝试改名迁移，真匹配不上的才删。
        // 必须在 RefreshSubList / RefreshManualList 之前跑，否则订阅和手动节点的
        // “总时长 / 总流量”算的还是旧数据（实测会显示 0s / -）。
        ReconcileHistoryData();

        RefreshSubList();
        RefreshManualList();

        // 从配置恢复上次的测速结果（启动时不用重新测）
        RestoreCachedTestResults();

        // 恢复上次的排序方式（ApplySort 内部会刷新列表）
        if (_sortColumn >= 0) ApplySort();
        else RefreshNodeCombo();
        // 节点数可能变了，刷新筛选下拉里的数量
        RebuildFilterCombo();

        // 启动默认目标 = 加速记录里第一个可用节点（没有则退回上次加速节点）
        if (_startupNodeSelectPending)
        {
            var def = DefaultStartNodeName(mustExistInNodes: true);
            if (def.Length > 0) _cfg.SelectedNode = def;
            _startupNodeSelectPending = false;
        }
        if (_startupHistorySelectPending)
        {
            _startupHistorySelectPending = false;
            SelectFirstHistoryRow();
        }
    }

    /// <summary>当前进程是否有管理员权限（TUN 模式必需）</summary>
    private static bool IsAdministrator()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    /// <summary>检查 TUN 虚拟网卡是否真的建起来了</summary>
    private static bool TunAdapterExists()
    {
        try
        {
            return System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
                .Any(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up &&
                          (n.Name.Contains("Meta", StringComparison.OrdinalIgnoreCase) ||
                           n.Name.Contains("mihomo", StringComparison.OrdinalIgnoreCase) ||
                           n.Description.Contains("Meta Tunnel", StringComparison.OrdinalIgnoreCase) ||
                           n.Description.Contains("wintun", StringComparison.OrdinalIgnoreCase)));
        }
        catch { return false; }
    }

    /// <summary>状态栏用的「正在加速节点」标签：地区旗 + 名字（过长截断，避免撑爆状态行）</summary>
    private string SessionNodeLabel()
    {
        var name = _sessionNode;
        if (string.IsNullOrEmpty(name)) return "未选节点";
        var node = _nodes.FirstOrDefault(x => x.Name == name);
        // 名字里已经带地区时不再拼前缀（避免 "HK-01" 变成 "[HK] HK-01"）
        var label = node?.Label ?? name;
        if (label.Length > 22) label = label[..22] + "…";
        return label;
    }

    /// <summary>
    /// 加速中的项目标签：直接列项目名（如“PUBG、Google”）。
    /// 不再用“已勾选 2 项”——勾了什么用户自己清楚，项目名才能一眼确认在加速什么。
    /// </summary>
    private string AccelItemsLabel()
    {
        var names = _items.Where(i => _cfg.SelectedItems.Contains(i.Key))
                          .Select(i => i.Name).ToList();
        if (names.Count == 0) return "";
        var text = names.Count <= 2
            ? string.Join("、", names)
            : $"{names[0]} 等 {names.Count} 项";
        if (text.Length > 20) text = text[..20] + "…";
        return text;
    }

    /// <summary>加速中的统一状态行（节点 + 加速项目），多处调用避免文案漂移</summary>
    /// <summary>
    /// 状态栏唯一的文本来源：只显示「状态：未加速」或「状态：加速中」。
    ///
    /// 以前这里有 46 处不同文案（节点数、勾选数、拉取进度、测速结果、各种操作反馈），
    /// 噪声很大。现在统一收敛成两种状态，操作反馈不再占用状态栏。
    /// </summary>
    private void RefreshBaseStatus()
    {
        if (_lblStatus == null || _lblStatus.IsDisposed) return;
        string text;
        if (_mihomo?.IsRunning == true)
        {
            // 加速中把正在使用的节点显示在状态栏，方便一眼确认当前出口
            var node = string.IsNullOrEmpty(_sessionNode) ? "" : SessionNodeLabel();
            text = node.Length > 0 ? $"状态：加速中 · 节点：{node}" : "状态：加速中";
        }
        else
        {
            text = "状态：未加速";
        }
        if (_lblStatus.Text == text) return;   // 避免无意义重绘
        _lblStatus.Text = text;
    }

    /// <summary>保留方法名供旧调用点使用，内容已统一</summary>
    private string AccelStatusLine() => "状态：加速中";

    /// <summary>刷新状态栏概览（加速中显示正在用的节点，未加速才显示节点总数）</summary>
    private void UpdateCheckedStatus()
    {
        RefreshBaseStatus();
    }

    /// <summary>
    /// 下载并替换最新的 geoip.metadb。
    ///
    /// 为什么需要手动点：自动更新会让内核在启动时联网，网络不通就卡十几秒
    /// （之前 GeoIP 缺失导致测速内核退出就是这么来的）。改成用户主动点，
    /// 失败也不影响已有功能。
    /// </summary>
    private async Task UpdateGeoIpAsync()
    {
        if (_btnUpdateGeo == null || _btnUpdateGeo.IsDisposed) return;
        var target = Path.Combine(AppContext.BaseDirectory, "geoip.metadb");
        _btnUpdateGeo.Enabled = false;
        _btnUpdateGeo.Text = "更新中";
        _lblGeoInfo.ForeColor = Color.FromArgb(90, 90, 90);
        _lblGeoInfo.Text = "GeoIP 库: 正在下载…";

        // 依次尝试多个源（GitHub 直连经常超时，jsdelivr 镜像更稳）
        var urls = new[]
        {
            "https://testingcf.jsdelivr.net/gh/MetaCubeX/meta-rules-dat@release/geoip.metadb",
            "https://cdn.jsdelivr.net/gh/MetaCubeX/meta-rules-dat@release/geoip.metadb",
            "https://github.com/MetaCubeX/meta-rules-dat/releases/download/latest/geoip.metadb",
        };

        string? err = null;
        byte[]? data = null;
        using (var http = new HttpClient { Timeout = TimeSpan.FromSeconds(45) })
        {
            http.DefaultRequestHeaders.UserAgent.ParseAdd("GameAccelerator/1.0");
            foreach (var url in urls)
            {
                try
                {
                    _lblGeoInfo.Text = $"GeoIP 库: 正在下载… {new Uri(url).Host}";
                    var bytes = await http.GetByteArrayAsync(url);
                    // 简单校验：MMDB 至少几 MB，且尾部含 build_epoch 标记
                    if (bytes.Length > 1_000_000 &&
                        System.Text.Encoding.ASCII.GetString(bytes, Math.Max(0, bytes.Length - 65536), Math.Min(65536, bytes.Length))
                            .Contains("build_epoch"))
                    {
                        data = bytes;
                        break;
                    }
                    err = "下载内容不是有效的 geoip.metadb";
                }
                catch (Exception ex) { err = ex.Message; }
            }
        }

        if (data == null)
        {
            _btnUpdateGeo.Enabled = true;
            _btnUpdateGeo.Text = "更新";
            _lblGeoInfo.Text = "GeoIP 库: 下载失败（" + (err ?? "未知错误") + "）";
            _lblGeoInfo.ForeColor = Color.FromArgb(200, 60, 60);
            return;
        }

        try
        {
            // 先备份旧文件，写入失败时能回滚
            var bak = target + ".bak";
            if (File.Exists(target))
            {
                try { File.Copy(target, bak, true); } catch { }
            }
            File.WriteAllBytes(target, data);

            // 写完后立即校验能否被内核读取（异步，不阻塞界面）
            var exe = Path.Combine(AppContext.BaseDirectory, _cfg.MihomoPath);
            var tmpCfg = Path.Combine(AppContext.BaseDirectory, ".geo-check.yaml");
            File.WriteAllText(tmpCfg,
                "mixed-port: 17890\nmode: rule\ndns:\n  enable: true\n  enhanced-mode: fake-ip\n" +
                "  fake-ip-range: 198.18.0.1/16\n  default-nameserver: [223.5.5.5]\n  nameserver: [223.5.5.5]\n" +
                "proxies: []\nrules:\n  - GEOIP,CN,DIRECT\n  - MATCH,DIRECT\n");
            var checkErr = await NodeProbe.ValidateConfigFileAsync(exe, tmpCfg, AppContext.BaseDirectory);
            try { File.Delete(tmpCfg); } catch { }

            if (checkErr != null)
            {
                // 校验失败：回滚
                try { if (File.Exists(bak)) File.Copy(bak, target, true); } catch { }
                _lblGeoInfo.Text = "GeoIP 库: 新文件校验未通过，已回滚";
                _lblGeoInfo.ForeColor = Color.FromArgb(200, 60, 60);
            }
            else
            {
                RefreshGeoIpInfo();
            }
        }
        catch (Exception ex)
        {
            _lblGeoInfo.Text = "GeoIP 库: 写入失败（" + ex.Message + "）";
            _lblGeoInfo.ForeColor = Color.FromArgb(200, 60, 60);
        }
        finally
        {
            _btnUpdateGeo.Enabled = true;
            _btnUpdateGeo.Text = "更新";
        }
    }

    /// <summary>安全的 fire-and-forget（异常写入状态栏，不会静默丢失）</summary>
    private void SafeFireAndForget(Func<Task> action)
    {
        _ = Task.Run(async () =>
        {
            try { await action(); }
            catch (Exception ex)
            {
                try
                {
                    if (!IsDisposed)
                        BeginInvoke(new Action(() => RefreshBaseStatus()));
                }
                catch { }
            }
        });
    }

    /// <summary>当前选中的节点（加速用这个）。选中行被搜索/过滤隐藏时，回退到上次选中的节点</summary>
    private NodeInfo? CurrentNode
    {
        get
        {
            if (_lstNodes.SelectedItems.Count > 0) return _lstNodes.SelectedItems[0].Tag as NodeInfo;

            // 加速中优先以“正在加速的节点”为准。
            // 列表刷新 / 搜索过滤会让 SelectedItems 变空，旧逻辑此时回退到 _cfg.SelectedNode
            // （上次保存的旧节点），于是 current != _sessionNode，按钮被误显示成“🔄 更换加速”，
            // 点它还会触发一次毫无意义的 SwitchNodeAsync。
            if (!string.IsNullOrEmpty(_sessionNode))
            {
                var running = _nodes.FirstOrDefault(n => n.Name == _sessionNode);
                if (running != null) return running;
            }

            var name = !string.IsNullOrEmpty(_cfg.SelectedNode) ? _cfg.SelectedNode : _sessionNode;
            return string.IsNullOrEmpty(name) ? null : _nodes.FirstOrDefault(n => n.Name == name);
        }
    }

    /// <summary>当前是否有搜索/过滤条件</summary>
    private bool HasNodeFilter
        => !string.IsNullOrWhiteSpace(_txtNodeSearch?.Text)
           || ((_cmbNodeFilter?.SelectedItem as FilterOption)?.Value.Length ?? 0) > 0;

    /// <summary>按搜索框 + 订阅下拉过滤后的可见节点（只影响显示，不动 _nodes）</summary>
    private List<NodeInfo> VisibleNodes()
    {
        var q = _txtNodeSearch?.Text.Trim() ?? "";
        var filter = (_cmbNodeFilter?.SelectedItem as FilterOption)?.Value ?? "";
        var list = new List<NodeInfo>(_nodes.Count);
        foreach (var n in _nodes)
        {
            if (filter.Length > 0)
            {
                var key = ResolveTrafficKey(n.Name);
                if (filter == ManualTrafficKey)
                {
                    if (key != ManualTrafficKey) continue;
                }
                else if (key != filter) continue;
            }
            if (q.Length > 0 && !NodeMatches(n, q)) continue;
            list.Add(n);
        }
        return list;
    }

    private static bool NodeMatches(NodeInfo n, string q)
        => n.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0
           || n.Region.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0
           || ProtocolLabel(n.Type).IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0;

    /// <summary>
    /// 读取 geoip.metadb 的构建日期并显示；过期（&gt;180 天）变红提示。
    ///
    /// metadb 是 MaxMind MMDB 格式，文件尾部的 metadata 里有 build_epoch（Unix 时间戳）。
    /// 注意 metadata 段是 mihomo 私有编码，不能按标准 MMDB 解析；
    /// 这里只在 "build_epoch" 字样后扫一个合理的 uint32，足够拿到日期。
    /// </summary>
    private void RefreshGeoIpInfo()
    {
        if (_lblGeoInfo == null || _lblGeoInfo.IsDisposed) return;
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "geoip.metadb");
            if (!File.Exists(path))
            {
                _lblGeoInfo.Text = "GeoIP 库: ⚠ 未找到 geoip.metadb（GEOIP,CN 规则会失效）";
                _lblGeoInfo.ForeColor = Color.FromArgb(200, 60, 60);
                return;
            }

            var bytes = File.ReadAllBytes(path);
            var marker = System.Text.Encoding.ASCII.GetBytes("build_epoch");
            int idx = -1;
            for (int i = bytes.Length - marker.Length - 1; i >= 0; i--)
            {
                bool hit = true;
                for (int k = 0; k < marker.Length; k++)
                    if (bytes[i + k] != marker[k]) { hit = false; break; }
                if (hit) { idx = i; break; }
            }

            DateTime? built = null;
            if (idx > 0)
            {
                // "build_epoch" 之后 2~3 字节是编码标记，再往后 4 字节是大端时间戳。
                // 扫一小段找合理值，避免依赖具体的 msgpack 标记位置。
                for (int off = idx + marker.Length; off <= idx + marker.Length + 6 && off + 4 <= bytes.Length; off++)
                {
                    uint v = (uint)(bytes[off] << 24 | bytes[off + 1] << 16 | bytes[off + 2] << 8 | bytes[off + 3]);
                    if (v >= 1_500_000_000 && v <= 2_100_000_000)
                    {
                        built = DateTimeOffset.FromUnixTimeSeconds(v).LocalDateTime;
                        break;
                    }
                }
            }

            if (built == null)
            {
                _lblGeoInfo.Text = "GeoIP 库: 已找到，但无法读取构建日期";
                _lblGeoInfo.ForeColor = Color.FromArgb(90, 90, 90);
                return;
            }

            var days = (int)(DateTime.Now - built.Value).TotalDays;
            if (days > 180)
            {
                _lblGeoInfo.Text = $"GeoIP 库: {built:yyyy-MM-dd}（{days} 天前）⚠ 已过期，建议更新 geoip.metadb";
                _lblGeoInfo.ForeColor = Color.FromArgb(200, 60, 60);
            }
            else
            {
                _lblGeoInfo.Text = $"GeoIP 库: {built:yyyy-MM-dd}（{days} 天前）✅";
                _lblGeoInfo.ForeColor = Color.FromArgb(70, 130, 70);
            }
        }
        catch (Exception ex)
        {
            _lblGeoInfo.Text = "GeoIP 库: 读取失败 " + ex.Message;
            _lblGeoInfo.ForeColor = Color.FromArgb(200, 60, 60);
        }
    }

    /// <summary>「订阅」过滤下拉的选项：Value 空 = 全部；__manual__ = 手动节点；否则订阅 URL</summary>
    private sealed class FilterOption
    {
        public string Text = "";
        public string Value = "";
        public override string ToString() => Text;
    }

    /// <summary>重建「订阅」过滤下拉（订阅增删/改备注后调用，保持原有选择）</summary>
    private void RebuildFilterCombo()
    {
        if (_cmbNodeFilter == null) return;
        var prev = (_cmbNodeFilter.SelectedItem as FilterOption)?.Value ?? "";
        _suppressNodeFilter = true;
        try
        {
            _cmbNodeFilter.Items.Clear();
            _cmbNodeFilter.Items.Add(new FilterOption { Text = $"全部节点 ({_nodes.Count})", Value = "" });
            foreach (var u in _cfg.SubscriptionUrls)
            {
                var c = _nodes.Count(n => ResolveTrafficKey(n.Name) == u);
                var disabled = _cfg.DisabledSubs.Contains(u) ? " · 已禁用" : "";
                _cmbNodeFilter.Items.Add(new FilterOption { Text = $"{SubShortName(u)} ({c}){disabled}", Value = u });
            }
            if (_cfg.ManualNodes.Count > 0)
            {
                var mc = _nodes.Count(n => ResolveTrafficKey(n.Name) == ManualTrafficKey);
                _cmbNodeFilter.Items.Add(new FilterOption { Text = $"手动节点 ({mc})", Value = ManualTrafficKey });
            }

            var idx = 0;
            for (int i = 1; i < _cmbNodeFilter.Items.Count; i++)
            {
                if (((FilterOption)_cmbNodeFilter.Items[i]!).Value != prev) continue;
                idx = i;
                break;
            }
            _cmbNodeFilter.SelectedIndex = idx;
        }
        finally { _suppressNodeFilter = false; }
    }

    /// <summary>订阅在节点列表里的前缀名：备注优先，否则用主机名（避免链接太长）</summary>
    private string SubShortName(string url)
    {
        if (_cfg.SubNotes.TryGetValue(url, out var note) && !string.IsNullOrWhiteSpace(note)) return note.Trim();
        try { return new Uri(url).Host; }
        catch { return "订阅"; }
    }

    /// <summary>订阅列表里显示的名字：备注优先，否则脱敏链接</summary>
    private string SubListName(string url)
    {
        if (_cfg.SubNotes.TryGetValue(url, out var note) && !string.IsNullOrWhiteSpace(note)) return note.Trim();
        return MaskUrl(url);
    }

    /// <summary>节点行显示名：订阅节点前加「[备注]」便于区分来源；手动节点保持原名</summary>
    private string NodeRowName(NodeInfo n)
    {
        var key = ResolveTrafficKey(n.Name);
        if (key == ManualTrafficKey) return n.Name;
        return $"[{SubShortName(key)}] {n.Name}";
    }

    /// <summary>刷新主节点列表（含放大窗口同步）</summary>
    /// <param name="keepScrollIndex">true = 保持滚动条位置（排序用）；false = 保持顶部节点可见（刷新用）</param>
    private void RefreshNodeCombo(bool keepScrollIndex = false)
    {
        _suppressNodeChange = true;
        try { FillNodeListView(_lstNodes, VisibleNodes(), keepScrollIndex); }
        finally { _suppressNodeChange = false; }
        UpdateCheckedStatus();
        RefreshHistoryList();
        RefreshBigNodeDialog();
    }

    /// <summary>
    /// 把节点填进任意 ListView（主节点列表 / 放大窗口共用），保证两处渲染完全一致。
    /// Tag 始终是 NodeInfo，交互代码不依赖显示文本。返回实际填的行数。
    /// </summary>
    private int FillNodeListView(ListView lv, IReadOnlyList<NodeInfo> nodes, bool keepScrollIndex)
    {
        var keepNames = new HashSet<string>();
        foreach (ListViewItem it in lv.SelectedItems)
            if ((it.Tag as NodeInfo)?.Name is { } nm) keepNames.Add(nm);
        // 加速中不用 _cfg.SelectedNode 兜底：那是上次保存的旧节点，
        // 会把用户刚点空白取消的选中又加回来，按钮跟着变回「更换」。
        // 启动首次填充也不自动选：默认目标由加速记录第一行决定。
        if (!_startupNodeSelectPending && keepNames.Count == 0 && _mihomo == null && !string.IsNullOrEmpty(_cfg.SelectedNode))
            keepNames.Add(_cfg.SelectedNode);
        var topName = (lv.TopItem?.Tag as NodeInfo)?.Name;
        var topIndex = lv.TopItem?.Index ?? 0;

        lv.BeginUpdate();
        try
        {
            lv.Items.Clear();
            foreach (var n in nodes)
            {
                var lvi = new ListViewItem(NodeRowName(n), FlagImageIndex(n.Region)) { Tag = n };
                // 旗帜已经画在行首图标位，地区列只放中文名（不再拼 emoji）
                lvi.SubItems.Add(NodeInfo.RegionText(n.Region));
                lvi.SubItems.Add(DelayText(n.ReachTested, n.ReachMs));
                lvi.SubItems.Add(RealDelayText(n));
                lvi.SubItems.Add(UdpDelayText(n));
                lvi.SubItems.Add(ProtocolLabel(n.Type));
                lvi.ToolTipText = BuildTooltip(n);
                ApplyRowHighlight(lvi, n);   // 正在加速/正在测速的行着色
                lv.Items.Add(lvi);
                if (keepNames.Contains(n.Name)) lvi.Selected = true;
            }
            // 只有无过滤时才自动选第一个，避免搜索/过滤把当前节点挤掉后悄悄换节点
            // 加速中不自动选第一个：用户点空白就是为了取消选中、恢复「停止加速」按钮，
            // 自动选中会把选中又加回去。
            // 启动首次填充也不自动选第一个（默认目标由加速记录第一行决定）。
            if (lv.SelectedItems.Count == 0 && lv.Items.Count > 0 && !HasNodeFilter && _mihomo == null && !_startupNodeSelectPending)
                lv.Items[0].Selected = true;

            // 恢复滚动位置
            if (keepScrollIndex)
            {
                var idx = Math.Min(topIndex, lv.Items.Count - 1);
                if (idx >= 0)
                {
                    try { lv.TopItem = lv.Items[idx]; } catch { }
                }
            }
            else if (topName != null)
            {
                var topItem = lv.Items.Cast<ListViewItem>()
                    .FirstOrDefault(i => (i.Tag as NodeInfo)?.Name == topName);
                if (topItem != null)
                {
                    lv.EnsureVisible(topItem.Index);
                    try { lv.TopItem = topItem; } catch { }
                }
            }
            return lv.Items.Count;
        }
        finally { lv.EndUpdate(); }
    }

    /// <summary>主列表刷新时同步放大窗口（如果开着）</summary>
    private void RefreshBigNodeDialog()
    {
        if (_nodeDlg == null || _nodeDlg.IsDisposed) return;
        _syncingDialog = true;
        try
        {
            var count = FillNodeListView(_nodeDlg.List, VisibleNodes(), keepScrollIndex: true);
            _nodeDlg.Text = $"节点列表（放大查看） · 显示 {count} / {_nodes.Count} 个";
        }
        finally { _syncingDialog = false; }
    }

    /// <summary>把放大窗口里选中的节点同步回主列表（加速/删除都基于主列表选中）</summary>
    private void SyncDialogSelectionToMain()
    {
        if (_nodeDlg == null || _nodeDlg.IsDisposed) return;
        var names = new HashSet<string>();
        foreach (ListViewItem it in _nodeDlg.List.SelectedItems)
            if ((it.Tag as NodeInfo)?.Name is { } nm) names.Add(nm);
        if (names.Count == 0) return;

        _suppressNodeChange = true;
        try
        {
            foreach (ListViewItem it in _lstNodes.Items)
                it.Selected = names.Contains((it.Tag as NodeInfo)?.Name ?? "");
        }
        finally { _suppressNodeChange = false; }
        UpdateStartButtonText();
    }

    /// <summary>打开「放大查看」节点窗口（交互与主列表完全一致）</summary>
    private void BtnOpenBigNodeList_Click(object? sender, EventArgs e)
    {
        if (_nodeDlg != null && !_nodeDlg.IsDisposed)
        {
            _nodeDlg.Activate();
            return;
        }

        _nodeDlg = new NodeListDialog(_rowHeightIcons);
        _nodeDlg.List.DoubleClick += (_, _) =>
        {
            SyncDialogSelectionToMain();
            StartFromNodeListAsync();
        };
        _nodeDlg.List.ColumnClick += (_, ce) =>
        {
            SyncDialogSelectionToMain();
            LstNodes_ColumnClick(null, ce);
        };
        _nodeDlg.List.SelectedIndexChanged += (_, _) =>
        {
            if (!_syncingDialog) SyncDialogSelectionToMain();
        };
        _nodeDlg.DeleteButton.Click += (_, _) =>
        {
            SyncDialogSelectionToMain();
            BtnDeleteNodes_Click(null, EventArgs.Empty);
        };
        _nodeDlg.FormClosed += (_, _) => { _nodeDlg = null; };

        _syncingDialog = true;
        try
        {
            var count = FillNodeListView(_nodeDlg.List, VisibleNodes(), keepScrollIndex: false);
            _nodeDlg.Text = $"节点列表（放大查看） · 显示 {count} / {_nodes.Count} 个";
        }
        finally { _syncingDialog = false; }
        _nodeDlg.Show(this);
    }

    /// <summary>只刷新 TCP/UDP 两列，不重建列表（保持滚动位置和选中状态）</summary>
    private void UpdateNodeDelays()
    {
        UpdateDelaysIn(_lstNodes);
        if (_nodeDlg != null && !_nodeDlg.IsDisposed) UpdateDelaysIn(_nodeDlg.List);
    }

    private void UpdateDelaysIn(ListView lv)
    {
        foreach (ListViewItem it in lv.Items)
        {
            if (it.Tag is not NodeInfo n) continue;
            it.SubItems[2].Text = DelayText(n.ReachTested, n.ReachMs);
            it.SubItems[3].Text = RealDelayText(n);
            it.SubItems[4].Text = UdpDelayText(n);
            it.ToolTipText = BuildTooltip(n);
        }
    }

    /// <summary>增量刷新单个节点行（测出一个显示一个）</summary>
    private void UpdateNodeRow(NodeInfo n)
    {
        if (IsDisposed) return;
        void Do()
        {
            UpdateNodeRowIn(_lstNodes, n);
            if (_nodeDlg != null && !_nodeDlg.IsDisposed) UpdateNodeRowIn(_nodeDlg.List, n);
        }
        if (_lstNodes.IsHandleCreated && _lstNodes.InvokeRequired) _lstNodes.BeginInvoke(new Action(Do));
        else Do();
    }

    private void UpdateNodeRowIn(ListView lv, NodeInfo n)
    {
        var it = lv.Items.Cast<ListViewItem>().FirstOrDefault(i => ReferenceEquals(i.Tag, n));
        if (it == null) return;
        it.SubItems[2].Text = DelayText(n.ReachTested, n.ReachMs);
        it.SubItems[3].Text = RealDelayText(n);
        it.SubItems[4].Text = UdpDelayText(n);
        it.ToolTipText = BuildTooltip(n);
    }

    /// <summary>
    /// 行高亮：正在测速的节点黄色，正在加速的节点绿色。
    /// 主列表和放大窗口共用同一套规则，两边看起来一致。
    /// </summary>
    private void ApplyRowHighlight(ListViewItem it, NodeInfo n)
    {
        if (!string.IsNullOrEmpty(_testingNodeName) && n.Name == _testingNodeName)
        {
            it.BackColor = Color.FromArgb(255, 246, 178);   // 淡黄：正在测
            it.ForeColor = Color.FromArgb(120, 80, 0);
        }
        else if (_mihomo?.IsRunning == true && !string.IsNullOrEmpty(_sessionNode) && n.Name == _sessionNode)
        {
            it.BackColor = Color.FromArgb(209, 240, 209);   // 淡绿：正在加速
            it.ForeColor = Color.FromArgb(0, 110, 40);
        }
        else
        {
            it.BackColor = Color.Empty;                     // 恢复默认
            it.ForeColor = Color.Empty;
        }
    }

    /// <summary>重刷所有行的高亮（加速开始/停止/切换、测速进度变化时调用）</summary>
    private void RefreshNodeHighlights()
    {
        void Do(ListView lv)
        {
            if (lv.IsDisposed) return;
            foreach (ListViewItem it in lv.Items)
                if (it.Tag is NodeInfo n) ApplyRowHighlight(it, n);
        }

        if (_lstNodes == null || _lstNodes.IsDisposed) return;
        if (_lstNodes.IsHandleCreated && _lstNodes.InvokeRequired)
        {
            try
            {
                _lstNodes.BeginInvoke(new Action(() =>
                {
                    Do(_lstNodes);
                    if (_nodeDlg != null && !_nodeDlg.IsDisposed) Do(_nodeDlg.List);
                }));
            }
            catch { }
            return;
        }
        Do(_lstNodes);
        if (_nodeDlg != null && !_nodeDlg.IsDisposed) Do(_nodeDlg.List);
    }

    /// <summary>
    /// 点击节点列表空白处 = 取消选中。
    /// 必要性：加速中单击别的节点后按钮会变成「更换加速」，此时没有任何地方能回到
    /// 「停止加速」，用户就被卡住了。点空白把选中清掉，CurrentNode 回退到 _sessionNode，
    /// 按钮自然变回「停止」。
    /// </summary>
    private void LstNodes_MouseClick(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        if (_lstNodes.GetItemAt(e.X, e.Y) != null) return;   // 点到节点行，交给 SelectedIndexChanged

        _suppressNodeChange = true;
        try { _lstNodes.SelectedItems.Clear(); }
        finally { _suppressNodeChange = false; }
        UpdateStartButtonText();
    }

    /// <summary>把测速失败详情写入日志文件，返回路径。用于事后定位（弹框文字不好复制）。</summary>
    private static string LogSpeedTestError(string title, string detail)
    {
        try
        {
            var dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GameAccelerator");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "speedtest-error.log");
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"===== {DateTime.Now:yyyy-MM-dd HH:mm:ss}  {title} =====");
            sb.AppendLine(detail);
            sb.AppendLine();
            File.AppendAllText(path, sb.ToString());
            return path;
        }
        catch { return "(日志写入失败)"; }
    }

    /// <summary>显示一个可选中/复制的错误对话框</summary>
    private void ShowCopyableError(string title, string text)
    {
        try
        {
            using var dlg = new Form
            {
                Text = title,
                Size = new Size(680, 420),
                StartPosition = FormStartPosition.CenterParent,
                FormBorderStyle = FormBorderStyle.Sizable,
                MinimizeBox = false
            };
            var tb = new TextBox
            {
                Multiline = true,
                ReadOnly = true,
                Dock = DockStyle.Fill,
                ScrollBars = ScrollBars.Both,
                WordWrap = false,
                Font = new Font("Consolas", 9),
                Text = text
            };
            var panel = new Panel { Dock = DockStyle.Bottom, Height = 44 };
            var btnCopy = new Button { Text = "复制全部", Size = new Size(100, 30), Location = new Point(12, 7) };
            btnCopy.Click += (_, _) =>
            {
                try { Clipboard.SetText(text); btnCopy.Text = "已复制"; } catch { }
            };
            var btnClose = new Button { Text = "关闭", Size = new Size(80, 30), Location = new Point(120, 7), DialogResult = DialogResult.OK };
            panel.Controls.AddRange(new Control[] { btnCopy, btnClose });
            dlg.Controls.Add(tb);
            dlg.Controls.Add(panel);
            dlg.AcceptButton = btnClose;
            dlg.CancelButton = btnClose;
            dlg.ShowDialog(this);
        }
        catch
        {
            MessageBox.Show(text, title);   // 兜底
        }
    }

    /// <summary>线程安全地更新状态栏（测速回调来自后台线程）</summary>
    private void SafeStatus(string text)
    {
        if (IsDisposed || _lblStatus.IsDisposed) return;
        if (_lblStatus.IsHandleCreated && _lblStatus.InvokeRequired)
            _lblStatus.BeginInvoke(new Action(() => { if (!_lblStatus.IsDisposed) RefreshBaseStatus(); }));
        else RefreshBaseStatus();
    }

    /// <summary>延迟列文本：未测 - / 不通 ✘ / 有值 xms</summary>
    private static string DelayText(bool tested, int ms) => !tested ? "-" : ms > 0 ? $"{ms}ms" : "✘";

    /// <summary>真连接列文本：带测法后缀（TCP/UDP），让人一眼看出这数值是怎么来的</summary>
    private static string RealDelayText(NodeInfo n)
    {
        if (!n.Tested) return "-";
        if (n.DelayMs <= 0) return "✘";
        var tag = n.DelayMethod switch
        {
            "UDP" => "U",
            "TCP" => "T",
            "" => "",
            _ => n.DelayMethod[..1]
        };
        return tag.Length > 0 ? $"{n.DelayMs}ms·{tag}" : $"{n.DelayMs}ms";
    }

    /// <summary>UDP 列文本：有丢包/抖动时给出简短标记</summary>
    private static string UdpDelayText(NodeInfo n)
    {
        // 实机观察结果优先：这是游戏真实对局产生的数据，比主动测速可信得多。
        // 主动测速用的是 STUN/NTP，测不出「到游戏服务器通不通」
        // （常见情况：STUN 通、游戏服务器无回包）。
        if (n.GameUdpOk == true)
            return n.UdpDelayMs > 0 ? $"{n.UdpDelayMs}ms ✅" : "✅ 双向";
        if (n.GameUdpOk == false)
            return "✘ 无回包";

        if (!n.UdpTested) return "-";
        if (n.UdpDelayMs <= 0) return "✘";
        var warn = n.UdpJitterMs > 120 || n.UdpLossPercent >= 50 ? "⚠" : "";
        return warn.Length > 0 ? $"{n.UdpDelayMs}ms{warn}" : $"{n.UdpDelayMs}ms";
    }

    /// <summary>协议列文本</summary>
    private static string ProtocolLabel(string type) => type.ToLowerInvariant() switch
    {
        "hysteria2" or "hy2" => "HY2",
        "hysteria" => "HY1",
        "vless" => "VLESS",
        "vmess" => "VMess",
        "trojan" => "Trojan",
        "ss" or "shadowsocks" => "SS",
        "ssr" => "SSR",
        "tuic" => "TUIC",
        "anytls" => "AnyTLS",
        "mieru" => "Mieru",
        "ssh" => "SSH",
        "wireguard" or "wg" => "WG",
        "socks5" => "SOCKS5",
        "http" => "HTTP",
        "snell" => "Snell",
        "openvpn" => "OpenVPN",
        "tailscale" => "Tailscale",
        "" => "-",
        _ => type.ToUpperInvariant()
    };

    /// <summary>行悬停说明：合并 TCP 连通与 UDP 的具体原因</summary>
    private string BuildTooltip(NodeInfo n)
    {
        var parts = new List<string>();
        var key = ResolveTrafficKey(n.Name);
        parts.Add(key == ManualTrafficKey ? "来源：手动节点" : $"来源订阅：{SubShortName(key)}");
        if (n.ReachTested)
            parts.Add(n.ReachMs > 0
                ? $"TCP 连通：{n.ReachMs}ms"
                : $"TCP 不通：{(string.IsNullOrEmpty(n.ReachNote) ? "连接失败" : n.ReachNote)}");

        if (n.Tested)
        {
            if (n.DelayMs > 0)
            {
                var how = string.IsNullOrEmpty(n.DelayMethod) ? "" : $"（{n.DelayMethod}）";
                var jit = n.DelayJitterMs > 0 ? $"，抖动±{n.DelayJitterMs}ms" : "";
                parts.Add($"真连接{how}：{n.DelayMs}ms{jit}");
            }
            else parts.Add("真连接：不可用");
        }

        if (n.UdpTested)
        {
            if (n.UdpDelayMs > 0)
            {
                var extra = new List<string>();
                if (n.UdpJitterMs > 0) extra.Add($"抖动±{n.UdpJitterMs}ms");
                if (n.UdpLossPercent > 0) extra.Add($"丢包 {n.UdpLossPercent}%");
                var tail = extra.Count > 0 ? "（" + string.Join("，", extra) + "）" : "";
                parts.Add($"游戏 UDP 探测：{n.UdpDelayMs}ms{tail}");
            }
            else
            {
                parts.Add(string.IsNullOrEmpty(n.UdpNote)
                    ? "不支持游戏 UDP（仅放行 DNS 等少数端口）" : n.UdpNote);
            }
        }

        // 实机观察（真实对局数据）——这是判断“能不能打对局”的最终依据
        if (n.GameUdpOk == true)
            parts.Add($"实机对局：✅ UDP 双向正常（观察 {n.GameUdpConns} 条连接）");
        else if (n.GameUdpOk == false)
            parts.Add($"实机对局：✘ 游戏 UDP 只有上行没有下行（{n.GameUdpConns} 条连接）\n" +
                      "    → 这个节点打不了对局，建议换节点");

        return string.Join("\n", parts);
    }

    /// <summary>点击列头切换排序（节点 / 地区 / TCP / UDP）</summary>
    private void LstNodes_ColumnClick(object? sender, ColumnClickEventArgs e)
    {
        if (_sortColumn == e.Column) _sortAscending = !_sortAscending;
        else { _sortColumn = e.Column; _sortAscending = true; }
        ApplySort();
        SaveConfig();   // 记住排序方式，下次打开保持一致
    }

    /// <summary>
    /// 自然排序：把字符串里的数字段按数值比较。
    /// 保证 us-1 &lt; us-2 &lt; us-10（而不是字典序的 us-1 &lt; us-10 &lt; us-2）。
    /// </summary>
    private static int NaturalCompare(string? a, string? b)
    {
        if (a == null) return b == null ? 0 : -1;
        if (b == null) return 1;

        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (char.IsDigit(a[i]) && char.IsDigit(b[j]))
            {
                int si = i, sj = j;
                while (i < a.Length && char.IsDigit(a[i])) i++;
                while (j < b.Length && char.IsDigit(b[j])) j++;

                // 去掉前导 0 后按长度、再按字典序比较 = 数值比较
                var na = a[si..i].TrimStart('0');
                var nb = b[sj..j].TrimStart('0');
                if (na.Length != nb.Length) return na.Length - nb.Length;
                var c = string.CompareOrdinal(na, nb);
                if (c != 0) return c;
            }
            else
            {
                var c = char.ToLowerInvariant(a[i]).CompareTo(char.ToLowerInvariant(b[j]));
                if (c != 0) return c;
                i++; j++;
            }
        }
        return (a.Length - i) - (b.Length - j);
    }

    /// <summary>按当前排序规则重排节点列表（保持选中和滚动位置）</summary>
    private void ApplySort()
    {
        if (_sortColumn < 0) return;

        // 列头箭头提示（主列表 + 放大窗口保持一致）
        for (int i = 0; i < _lstNodes.Columns.Count && i < NodeColNames.Length; i++)
            _lstNodes.Columns[i].Text = NodeColNames[i];
        if (_sortColumn < NodeColNames.Length)
            _lstNodes.Columns[_sortColumn].Text = NodeColNames[_sortColumn] + (_sortAscending ? " ↑" : " ↓");
        if (_nodeDlg != null && !_nodeDlg.IsDisposed)
        {
            for (int i = 0; i < _nodeDlg.List.Columns.Count && i < NodeColNames.Length; i++)
                _nodeDlg.List.Columns[i].Text = NodeColNames[i];
            if (_sortColumn < NodeColNames.Length)
                _nodeDlg.List.Columns[_sortColumn].Text = NodeColNames[_sortColumn] + (_sortAscending ? " ↑" : " ↓");
        }

        var dir = _sortAscending ? 1 : -1;
        int TcpKey(NodeInfo n) => n.Tested && n.DelayMs > 0 ? n.DelayMs : int.MaxValue;
        int UdpKey(NodeInfo n) => n.UdpTested && n.UdpDelayMs > 0 ? n.UdpDelayMs : int.MaxValue;

        _nodes.Sort((x, y) =>
        {
            switch (_sortColumn)
            {
                case 0: // 节点名：自然排序
                    return NaturalCompare(x.Name, y.Name) * dir;

                case 1: // 地区：先按地区，再按名字
                {
                    var c = string.CompareOrdinal(x.Region, y.Region);
                    return c != 0 ? c * dir : NaturalCompare(x.Name, y.Name);
                }

                case 2: // TCP 连通：未测/不通的排最后
                {
                    int Key(NodeInfo m) => m.ReachTested && m.ReachMs > 0 ? m.ReachMs : int.MaxValue;
                    var kx = Key(x); var ky = Key(y);
                    if (kx == int.MaxValue || ky == int.MaxValue) return kx.CompareTo(ky);
                    var c = kx.CompareTo(ky) * dir;
                    return c != 0 ? c : NaturalCompare(x.Name, y.Name);
                }

                case 3: // 真连接：未测的永远排最后，相同时按名字
                {
                    var kx = TcpKey(x); var ky = TcpKey(y);
                    if (kx == int.MaxValue || ky == int.MaxValue) return kx.CompareTo(ky);
                    var c = kx.CompareTo(ky) * dir;
                    return c != 0 ? c : NaturalCompare(x.Name, y.Name);
                }

                case 4: // UDP：同上
                {
                    var kx = UdpKey(x); var ky = UdpKey(y);
                    if (kx == int.MaxValue || ky == int.MaxValue) return kx.CompareTo(ky);
                    var c = kx.CompareTo(ky) * dir;
                    return c != 0 ? c : NaturalCompare(x.Name, y.Name);
                }

                case 5: // 协议：按名称
                {
                    var c = string.CompareOrdinal(x.Type, y.Type);
                    return c != 0 ? c * dir : NaturalCompare(x.Name, y.Name);
                }

                default:
                    return 0;
            }
        });

        RefreshNodeCombo(keepScrollIndex: true);
        RefreshBaseStatus();
    }

    /// <summary>按名字选中节点（单选）</summary>
    private void SelectNodeInList(string name)
    {
        _suppressNodeChange = true;
        try
        {
            foreach (ListViewItem it in _lstNodes.Items) it.Selected = false;
            foreach (ListViewItem it in _lstNodes.Items)
            {
                if ((it.Tag as NodeInfo)?.Name != name) continue;
                it.Selected = true;
                it.Focused = true;
                _lstNodes.EnsureVisible(it.Index);
                break;
            }
        }
        finally { _suppressNodeChange = false; }
    }

    /// <summary>加速中切换节点 → 立即生效并校验</summary>
    private void LstNodes_SelectedIndexChanged(object? sender, EventArgs e)
    {
        if (_suppressNodeChange || _applyingConfig) return;
        UpdateStartButtonText();
        SyncMainSelectionToDialog();   // 主列表选什么，放大窗口也选什么
    }

    /// <summary>主列表选中变化 → 同步到放大窗口（用 _syncingDialog 防循环）</summary>
    private void SyncMainSelectionToDialog()
    {
        if (_nodeDlg == null || _nodeDlg.IsDisposed || _syncingDialog) return;
        var names = new HashSet<string>();
        foreach (ListViewItem it in _lstNodes.SelectedItems)
            if ((it.Tag as NodeInfo)?.Name is { } nm) names.Add(nm);
        if (names.Count == 0) return;

        _syncingDialog = true;
        try
        {
            foreach (ListViewItem it in _nodeDlg.List.Items)
                it.Selected = names.Contains((it.Tag as NodeInfo)?.Name ?? "");
        }
        finally { _syncingDialog = false; }
    }

    /// <summary>检查端口是否空闲</summary>
    private static bool PortFree(int port)
    {
        try
        {
            using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch { return false; }
    }

    /// <summary>挑一组空闲端口（mixed-port + socks-port 连续两个，以及 API 端口）</summary>
    private static (int basePort, int apiPort) PickFreePorts(int basePort, int apiPort)
    {
        int b = basePort;
        for (int i = 0; i < 20 && !(PortFree(b) && PortFree(b + 1)); i++) b += 10;
        int a = apiPort;
        for (int i = 0; i < 20 && !PortFree(a); i++) a += 10;
        return (b, a);
    }

    /// <summary>
    /// 订阅/节点链接脱敏：路径里的 uuid/token 段截断，query 参数值全部打码。
    /// 双击可复制原始链接。
    /// </summary>
    private static string MaskUrl(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return "";
        try
        {
            var uri = new Uri(url);

            // 路径：长段（uuid/token）只留头尾
            var segs = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(seg => seg.Length > 16 ? seg[..8] + "…" : seg)
                .ToList();
            var path = segs.Count > 0 ? "/…/" + string.Join("/", segs.TakeLast(2)) : "";

            // query：只保留参数名，值全部打码
            var pairs = uri.Query.TrimStart('?')
                .Split('&', StringSplitOptions.RemoveEmptyEntries)
                .Select(pr => pr.Split('=', 2)[0] + "=****")
                .ToList();
            var q = pairs.Count switch
            {
                0 => "",
                <= 3 => "?" + string.Join("&", pairs),
                _ => "?" + string.Join("&", pairs.Take(2)) + $"…({pairs.Count} 个参数)"
            };

            return $"{uri.Host}{path}{q}";
        }
        catch
        {
            return url.Length > 26 ? url[..12] + "****" + url[^6..] : "****";
        }
    }

    /// <summary>加速记录按界面显示顺序排序：置顶的在前，其余按开始时间新到旧</summary>
    private IEnumerable<AccelRecord> OrderedHistory()
        => _cfg.AccelRecords.OrderByDescending(r => r.Pinned).ThenByDescending(r => r.StartTime);

    /// <summary>
    /// 默认加速节点：加速记录里显示的第一个可用节点（置顶优先，再按开始时间），
    /// 找不到时退回上次加速节点；都没有则返回空串。
    /// </summary>
    private string DefaultStartNodeName(bool mustExistInNodes)
    {
        foreach (var r in OrderedHistory())
        {
            if (!mustExistInNodes || _nodes.Any(n => n.Name == r.NodeName)) return r.NodeName;
        }
        if (!string.IsNullOrEmpty(_cfg.LastAccelNode) &&
            (!mustExistInNodes || _nodes.Any(n => n.Name == _cfg.LastAccelNode)))
            return _cfg.LastAccelNode;
        return "";
    }

    /// <summary>启动时选中加速记录第一行（它对应的就是默认加速目标）</summary>
    private void SelectFirstHistoryRow()
    {
        if (_lstHistory == null || _lstHistory.IsDisposed) return;
        if (_lstHistory.Items.Count == 0 || _lstHistory.Items[0].Tag is not AccelRecord) return;
        _lstHistory.SelectedItems.Clear();
        _lstHistory.Items[0].Selected = true;
        _lstHistory.Items[0].Focused = true;
        _lstHistory.EnsureVisible(0);
    }

    /// <summary>
    /// 用户在加速记录里选中某一行时，把它同步为当前目标节点：
    /// 加速中——选中正在加速的节点时按钮回到「停止加速」，选别的节点时是「更换加速」；
    /// 未加速——它就是下一次默认加速的节点。
    /// </summary>
    private void LstHistory_SelectedIndexChanged(object? sender, EventArgs e)
    {
        if (_lstHistory.SelectedItems.Count == 0) return;
        if (_lstHistory.SelectedItems[0].Tag is not AccelRecord rec) return;
        if (!_nodes.Any(n => n.Name == rec.NodeName)) return;
        _cfg.SelectedNode = rec.NodeName;
        // 同步节点列表选中：找不到（被搜索/过滤隐藏）时会清掉旧选中，
        // CurrentNode 会回退到正在加速的节点（或 _cfg.SelectedNode），按钮不会卡在“更换加速”。
        SelectNodeInList(rec.NodeName);
        UpdateStartButtonText();
    }

    /// <summary>刷新加速记录列表（节点 / 时长 / 流量）</summary>
    private void RefreshHistoryList()
    {
        if (_lstHistory == null || _lstHistory.IsDisposed) return;
        _lstHistory.Items.Clear();

        // 置顶的排最前，其余按开始时间从新到旧
        var ordered = _cfg.AccelRecords
            .OrderByDescending(r => r.Pinned)
            .ThenByDescending(r => r.StartTime);
        foreach (var r in ordered)
        {
            var node = _nodes.FirstOrDefault(n => n.Name == r.NodeName);
            // 名字自带地区的直接用名字，GeoIP 补出来的才加 "[HK]" 前缀
            var label = node != null ? node.Label : r.NodeName;
            // 手动节点的备注要跟着手动节点页走：
            // 备注存在 ManualNodeNotes（按链接），而记录只存节点名，
            // 不反查的话手动节点改完备注/改名，这里还是旧内容。
            var manualNote = _cfg.FindManualNodeNote(r.NodeName);
            if (manualNote.Length > 0) label = $"[{manualNote}] {label}";
            // 旗帜：优先用当前节点对象的地区；节点已从订阅消失时回退到从名字推断
            var region = node?.Region ?? NodeInfo.DetectRegionFromEmoji(r.NodeName);
            if (region == "?") region = NodeInfo.DetectRegion(r.NodeName);
            var lvi = new ListViewItem($"{(r.Pinned ? "📌 " : "")}{label}", FlagImageIndex(region)) { Tag = r };
            // 本次会话：时长 + 流量合在同一栏
            lvi.SubItems.Add(r.SessionText);
            // 累计：该节点所有会话的时长 + 流量
            lvi.SubItems.Add(r.TotalText);
            // 备注列：手动节点备注优先（它是节点级、会跟随编辑），否则用记录自己的备注
            lvi.SubItems.Add(manualNote.Length > 0 ? manualNote : r.Note);
            _lstHistory.Items.Add(lvi);
        }
        if (_lstHistory.Items.Count == 0)
            _lstHistory.Items.Add(new ListViewItem("（还没有加速记录，加速一次就会记下来）"));
    }

    /// <summary>
    /// 双击加速记录：直接启动代理（未加速则开始，已加速则切到该节点），
    /// 并把它提升到记录第一位（不删除），流量/时长实时同步。
    /// </summary>
    private async void StartFromHistoryAsync()
    {
        if (_lstHistory.SelectedItems.Count == 0) return;
        if (_lstHistory.SelectedItems[0].Tag is not AccelRecord r) return;

        var node = _nodes.FirstOrDefault(n => n.Name == r.NodeName);
        if (node == null)
        {
            MessageBox.Show($"节点「{r.NodeName}」已不存在（订阅变更或已删除）", "加速记录");
            return;
        }

        SelectNodeInList(r.NodeName);

        if (_mihomo?.IsRunning == true)
        {
            if (_sessionNode != node.Name) await SwitchNodeAsync(node.Name);
            TouchRecord(node.Name);
            RefreshBaseStatus();
        }
        else
        {
            // 未加速：直接走开始加速流程（内部会把它放到记录第一位）
            BtnStart_Click(null, EventArgs.Empty);
        }
    }

    /// <summary>
    /// 双击节点列表中的节点：直接加速。
    /// 未加速 → 开始加速；已加速且是别的节点 → 切换到该节点（与历史记录双击一致）。
    /// </summary>
    private async void StartFromNodeListAsync()
    {
        var node = CurrentNode;
        if (node == null) return;

        if (_mihomo?.IsRunning == true)
        {
            if (_sessionNode != node.Name) await SwitchNodeAsync(node.Name);
            TouchRecord(node.Name);
            RefreshBaseStatus();
        }
        else
        {
            BtnStart_Click(null, EventArgs.Empty);
        }
    }

    /// <summary>删除选中的加速记录</summary>
    private void BtnDelHistory_Click(object? sender, EventArgs e)
    {
        if (_lstHistory.SelectedItems.Count == 0)
        {
            MessageBox.Show("请先在加速记录里选中要删除的记录（可按住左键框选多条）", "删除记录");
            return;
        }

        // 删除所有选中的记录（框选多条时一次删完，而不是只删第一条）
        var recs = _lstHistory.SelectedItems.Cast<ListViewItem>()
            .Select(i => i.Tag as AccelRecord)
            .Where(r => r != null)
            .Cast<AccelRecord>()
            .ToList();
        if (recs.Count == 0) return;

        foreach (var rec in recs)
        {
            _cfg.AccelRecords.Remove(rec);
            // 删的正好是正在加速的节点：把会话基线归零。
            // 否则停止加速时“基线 + 本次”又把刚删掉的旧累计写回去了。
            if (rec.NodeName == _sessionNode)
            {
                _sessionBaseUp = 0;
                _sessionBaseDown = 0;
                _sessionBaseDur = 0;
            }
        }

        SaveConfig();
        RefreshHistoryList();
        RefreshManualList();   // 手动节点的“总时长 / 总流量”也来自记录，同步刷新
        RefreshBaseStatus();
    }

    /// <summary>置顶 / 取消置顶：作用于所有选中记录（全部已置顶 → 取消，否则全部置顶）</summary>
    private void TogglePinHistory()
    {
        var recs = _lstHistory.SelectedItems.Cast<ListViewItem>()
            .Select(i => i.Tag as AccelRecord).Where(r => r != null).Cast<AccelRecord>().ToList();
        if (recs.Count == 0)
        {
            MessageBox.Show("请先在加速记录里选中要置顶的记录", "置顶");
            return;
        }

        bool pin = !recs.All(r => r.Pinned);
        foreach (var r in recs) r.Pinned = pin;
        SaveConfig();
        RefreshHistoryList();
        RefreshBaseStatus();
    }

    /// <summary>编辑备注：优先作用于右键点中的那一行，否则第一选中的</summary>
    private void EditHistoryNote()
    {
        var rec = (_histRightItem?.Tag as AccelRecord)
                  ?? _lstHistory.SelectedItems.Cast<ListViewItem>()
                      .Select(i => i.Tag as AccelRecord).FirstOrDefault();
        if (rec == null)
        {
            MessageBox.Show("请先在加速记录里选中一条记录", "编辑备注");
            return;
        }

        var note = EditNoteDialog(rec.Note);
        if (note == null) return;   // 取消

        rec.Note = note;
        SaveConfig();
        RefreshHistoryList();
        RefreshBaseStatus();
    }

    /// <summary>备注编辑对话框（多行）。返回 null = 用户取消</summary>
    private string? EditNoteDialog(string current)
    {
        using var dlg = new Form
        {
            Text = "编辑备注",
            Size = new Size(440, 220),
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MinimizeBox = false,
            MaximizeBox = false
        };

        var tb = new TextBox
        {
            Multiline = true,
            Dock = DockStyle.Fill,
            Text = current,
            ScrollBars = ScrollBars.Vertical,
            Font = new Font("Microsoft YaHei", 9)
        };

        var panel = new Panel { Dock = DockStyle.Bottom, Height = 42 };
        var ok = new Button { Text = "确定", DialogResult = DialogResult.OK, Size = new Size(80, 28), Location = new Point(240, 7) };
        var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, Size = new Size(80, 28), Location = new Point(330, 7) };
        panel.Controls.AddRange(new Control[] { ok, cancel });

        dlg.Controls.Add(tb);       // 先加 Fill，后加 Bottom（Dock 时后添加的先占位）
        dlg.Controls.Add(panel);
        dlg.AcceptButton = ok;
        dlg.CancelButton = cancel;

        return dlg.ShowDialog(this) == DialogResult.OK ? tb.Text.Trim() : null;
    }

    /// <summary>实时刷新加速流量显示</summary>
    private void UpdateTrafficUi(long upPerSec, long downPerSec)
    {
        try
        {
            if (_lblTraffic.IsDisposed) return;
            _lblTraffic.BeginInvoke(new Action(() =>
            {
                if (_lblTraffic.IsDisposed) return;
                var totalUp = Interlocked.Read(ref _sessionUp);
                var totalDown = Interlocked.Read(ref _sessionDown);
                _lblTraffic.Text =
                    $"↑ {AccelRecord.FormatBytes(upPerSec)}/s   ↓ {AccelRecord.FormatBytes(downPerSec)}/s\n" +
                    $"累计 ↑ {AccelRecord.FormatBytes(totalUp)}   ↓ {AccelRecord.FormatBytes(totalDown)}";
                UpdateSessionHistoryRow();   // 同步历史记录里的时长/流量
                UpdateSubTrafficLiveRows();  // 同步订阅列表里的累计流量列
            }));
        }
        catch { }
    }

    /// <summary>根据加速状态和选中的节点更新按钮文字</summary>
    private void UpdateStartButtonText()
    {
        if (_mihomo == null)
        {
            _btnStart.Text = "🚀 开始加速";
            _btnStart.BackColor = Color.FromArgb(40, 167, 69);
            return;
        }

        var current = CurrentNode?.Name;
        if (!string.IsNullOrEmpty(current) && current != _sessionNode)
        {
            _btnStart.Text = "🔄 更换加速";
            _btnStart.BackColor = Color.FromArgb(255, 152, 0);   // 橙色
        }
        else
        {
            _btnStart.Text = "⏹ 停止加速";
            _btnStart.BackColor = Color.FromArgb(220, 53, 69);
        }
    }

    /// <summary>加速中切换节点：切组 → 断开旧连接 → 重新统计</summary>
    private async Task SwitchNodeAsync(string newNode)
    {
        if (_mihomo == null || !_mihomo.IsRunning) return;

        _starting = true;
        _btnStart.Enabled = false;
        try
        {
            RefreshBaseStatus();

            RecordSession(_sessionNode);   // 先把旧会话记下来

            var (ok, msg) = await _mihomo.SelectNodeAsync(ConfigGenerator.MainGroupName, newNode);
            if (!ok)
            {
                RefreshBaseStatus();
                return;
            }

            // 断开所有旧连接，防止已有连接继续走旧节点
            await _mihomo.CloseAllConnectionsAsync();
            await Task.Delay(300);

            var now = await _mihomo.GetGroupNowAsync(ConfigGenerator.MainGroupName);
            if (now != newNode)
            {
                RefreshBaseStatus();
                return;
            }

            _sessionNode = newNode;
            StartTrafficMonitor();
            TouchRecord(newNode);
            RefreshBaseStatus();
            RefreshNodeHighlights();   // 绿色高亮跟着新节点走
        }
        finally
        {
            _btnStart.Enabled = true;
            _starting = false;
            UpdateStartButtonText();
        }
    }

    /// <summary>开始统计本次加速的流量（订阅 mihomo 的 /traffic 流）</summary>
    private void StartTrafficMonitor()
    {
        StopTrafficMonitor();
        _sessionUp = 0;
        _sessionDown = 0;
        _sessionStart = DateTime.Now;

        // 只在真正开始新会话时取基线（切节点走 SwitchNodeAsync → 这里）。
        // 不能放在 TouchRecord：已加速时双击同一节点也会调 TouchRecord，
        // 那时 rec 已经含有本次流量，重取基线会把本次流量算两遍。
        var baseRec = _cfg.AccelRecords.FirstOrDefault(x => x.NodeName == _sessionNode);
        _sessionBaseUp = baseRec?.UploadBytes ?? 0;
        _sessionBaseDown = baseRec?.DownloadBytes ?? 0;
        _sessionBaseDur = baseRec?.DurationSeconds ?? 0;

        _trafficCts = new CancellationTokenSource();
        var token = _trafficCts.Token;
        var apiPort = _cfg.ApiPort;

        _ = Task.Run(async () =>
        {
            try
            {
                using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
                using var resp = await http.GetAsync($"http://127.0.0.1:{apiPort}/traffic",
                    HttpCompletionOption.ResponseHeadersRead, token);
                resp.EnsureSuccessStatusCode();
                using var stream = await resp.Content.ReadAsStreamAsync(token);
                using var reader = new StreamReader(stream);
                while (!token.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(token);
                    if (line == null) break;
                    if (!line.TrimStart().StartsWith("{")) continue;
                    var up = GetJsonLong(line, "up");
                    var down = GetJsonLong(line, "down");
                    Interlocked.Add(ref _sessionUp, up);
                    Interlocked.Add(ref _sessionDown, down);
                    UpdateTrafficUi(up, down);
                }
            }
            catch { /* 停止时取消会抛异常，忽略 */ }
        }, token);

        // 同时监控“游戏 UDP 是否双向”——这是判断当前节点能不能打对局的唯一可靠依据。
        // 复用同一个 token，停止加速时一起停。
        StartGameUdpMonitor(token);
    }

    /// <summary>
    /// 监控游戏进程的 UDP 是否双向（能不能打对局）。
    ///
    /// 为什么需要：判断“节点能不能打游戏”不能看 STUN（STUN 通但游戏服务器不通是常见情况），
    /// 也不能看栈类型（已证明 system 栈下同样会出现只有上行）。
    /// 唯一可靠的依据是：游戏进程实际发出的 UDP 有没有收到下行。
    ///
    /// 逻辑：每 2 秒拉一次 /connections，只看已勾选游戏的进程名。
    ///   有任一 UDP 连接 down &gt; 0        → 判定该节点可用（GameUdpOk = true）
    ///   持续 15 秒 up 在涨但 down 全是 0 → 判定该节点 UDP 不通（GameUdpOk = false）
    /// 结果写回当前节点的 NodeInfo，并刷新列表对应行。
    /// </summary>
    private void StartGameUdpMonitor(CancellationToken token)
    {
        var apiPort = _cfg.ApiPort;
        // 进程名在主线程先算好，避免后台线程反复读 _items / _cfg 造成并发问题
        var gameProcs = _items
            .Where(i => _cfg.SelectedItems.Contains(i.Key))
            .SelectMany(i => i.ProcessNames)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (gameProcs.Count == 0) return;

        _ = Task.Run(async () =>
        {
            var upSince = new Dictionary<string, (long up, DateTime t)>();
            bool? decided = null;
            while (!token.IsCancellationRequested)
            {
                try { await Task.Delay(2000, token); } catch { break; }
                if (token.IsCancellationRequested) break;

                var conns = await FetchUdpConnectionsAsync(apiPort, token);
                if (conns == null) continue;

                var now = DateTime.Now;
                bool anyDown = false;
                var seen = new HashSet<string>();
                foreach (var (proc, dst, up, down) in conns)
                {
                    if (!gameProcs.Contains(proc)) continue;
                    var key = $"{proc}|{dst}";
                    seen.Add(key);
                    if (down > 0) anyDown = true;
                    if (!upSince.ContainsKey(key)) upSince[key] = (up, now);
                }

                // 清掉已经不存在的连接，避免字典无限增长
                foreach (var k in upSince.Keys.Where(k => !seen.Contains(k)).ToList())
                    upSince.Remove(k);

                if (anyDown && decided != true)
                {
                    decided = true;
                    PostUdpResult(true, upSince.Count);
                }
                else if (!anyDown && decided == null && upSince.Count > 0)
                {
                    // 有连接、且都在涨 up 但一直没 down，且持续超过 15 秒 → 判定不通
                    var oldest = upSince.Values.Min(v => v.t);
                    if ((now - oldest).TotalSeconds >= 15)
                    {
                        decided = false;
                        PostUdpResult(false, upSince.Count);
                    }
                }
            }
        }, token);
    }

    /// <summary>把 UDP 观察结果写回节点并刷新界面（线程安全）</summary>
    private void PostUdpResult(bool ok, int connCount)
    {
        try
        {
            if (IsDisposed) return;
            BeginInvoke(new Action(() =>
            {
                if (IsDisposed) return;
                var n = _nodes.FirstOrDefault(x => x.Name == _sessionNode);
                if (n == null) return;
                n.GameUdpOk = ok;
                n.GameUdpConns = connCount;
                RefreshNodeCombo();   // 让「UDP(游戏)」列显示实测结果
            }));
        }
        catch { /* 窗口正在关闭时忽略 */ }
    }

    /// <summary>JSON 值转 int，兼容数字和字符串两种形态（mihomo 端口字段是字符串）</summary>
    private static int JsonInt(System.Text.Json.JsonElement e) => e.ValueKind switch
    {
        System.Text.Json.JsonValueKind.Number => e.TryGetInt32(out var n) ? n : 0,
        System.Text.Json.JsonValueKind.String => int.TryParse(e.GetString(), out var m) ? m : 0,
        _ => 0
    };

    /// <summary>JSON 值转 long，兼容数字和字符串两种形态</summary>
    private static long JsonLong(System.Text.Json.JsonElement e) => e.ValueKind switch
    {
        System.Text.Json.JsonValueKind.Number => e.TryGetInt64(out var n) ? n : 0,
        System.Text.Json.JsonValueKind.String => long.TryParse(e.GetString(), out var m) ? m : 0,
        _ => 0
    };

    /// <summary>拉 /connections，只返回 UDP 连接的 (进程名, 目标, up, down)</summary>
    private static async Task<List<(string proc, string dst, long up, long down)>?> FetchUdpConnectionsAsync(
        int apiPort, CancellationToken ct)
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
            var json = await http.GetStringAsync($"http://127.0.0.1:{apiPort}/connections", ct);
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            var list = new List<(string, string, long, long)>();
            if (!doc.RootElement.TryGetProperty("connections", out var arr) ||
                arr.ValueKind != System.Text.Json.JsonValueKind.Array) return list;

            foreach (var c in arr.EnumerateArray())
            {
                if (!c.TryGetProperty("metadata", out var m)) continue;
                var net = m.TryGetProperty("network", out var nv) ? nv.GetString() : null;
                if (!string.Equals(net, "udp", StringComparison.OrdinalIgnoreCase)) continue;

                var proc = m.TryGetProperty("process", out var pv) ? (pv.GetString() ?? "") : "";
                var ip = m.TryGetProperty("destinationIP", out var iv) ? (iv.GetString() ?? "") : "";
                // 注意：mihomo 的 /connections 里 destinationPort 是【字符串】（"25342"），
                // 不是数字。直接 TryGetInt32 会抛 InvalidOperationException，
                // 被外层 catch 吞掉 → 整个监控静默返回 null。必须按 ValueKind 分支。
                var port = m.TryGetProperty("destinationPort", out var ptv)
                    ? JsonInt(ptv) : 0;
                long up = c.TryGetProperty("upload", out var uv) ? JsonLong(uv) : 0;
                long down = c.TryGetProperty("download", out var dv) ? JsonLong(dv) : 0;
                list.Add((proc, $"{ip}:{port}", up, down));
            }
            return list;
        }
        catch { return null; }
    }

    private void StopTrafficMonitor()
    {
        try { _trafficCts?.Cancel(); } catch { }
        try { _trafficCts?.Dispose(); } catch { }
        _trafficCts = null;
    }

    private static long GetJsonLong(string json, string key)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty(key, out var v) && v.TryGetInt64(out var n) ? n : 0;
        }
        catch { return 0; }
    }

    /// <summary>把本次加速会话写进记录（节点 + 时长 + 流量）</summary>
    private void RecordSession(string? nodeName)
    {
        StopTrafficMonitor();
        if (string.IsNullOrEmpty(nodeName)) return;

        var dur = (int)Math.Max(1, (DateTime.Now - _sessionStart).TotalSeconds);
        var up = Interlocked.Read(ref _sessionUp);
        var down = Interlocked.Read(ref _sessionDown);

        // 一个节点只保留一条记录，字段存的是“累计值”。
        // 旧实现是 RemoveAll + 插入一条只含本次流量的新记录，
        // —— 那样每加速一次就把历史流量全抹掉了；而且备注/置顶也得靠手写拷贝保留。
        var rec = _cfg.AccelRecords.FirstOrDefault(x => x.NodeName == nodeName);
        if (rec == null)
        {
            rec = new AccelRecord { NodeName = nodeName };
            _cfg.AccelRecords.Insert(0, rec);
        }

        // 用“基线 + 本次”赋值（而不是 +=）：会话中实时同步已经写过一次，
        // 再累加会双计。下面的实时同步用的是同一公式，所以两边幂等。
        rec.SessionUploadBytes = up;
        rec.SessionDownloadBytes = down;
        rec.SessionDurationSeconds = dur;      // 本次会话时长（与累计 DurationSeconds 分开）
        rec.UploadBytes = _sessionBaseUp + up;
        rec.DownloadBytes = _sessionBaseDown + down;
        rec.DurationSeconds = _sessionBaseDur + dur;
        if (rec.StartTime == default) rec.StartTime = _sessionStart;

        // 订阅累计流量（独立于加速记录：记录被挤掉/删除后，这里的累计值仍保留）
        var key = ResolveTrafficKey(nodeName);
        if (!_cfg.SubTraffic.TryGetValue(key, out var stat))
        {
            stat = new TrafficStat();
            _cfg.SubTraffic[key] = stat;
        }
        stat.UploadBytes += up;
        stat.DownloadBytes += down;
        stat.DurationSeconds += dur;      // 订阅维度的总时长（与流量同口径累计）

        _cfg.LastAccelNode = nodeName;
        SaveConfig();
        RefreshHistoryList();
        RefreshSubList();
    }

    /// <summary>
    /// 开始使用某节点时立即把它放到记录第一位（双击记录 / 新开始加速都走这里），
    /// 已有记录不删除，只提升到第一；其流量/时长随后由会话实时同步。
    /// </summary>
    private void TouchRecord(string? nodeName)
    {
        if (string.IsNullOrEmpty(nodeName)) return;

        var rec = _cfg.AccelRecords.FirstOrDefault(x => x.NodeName == nodeName);
        if (rec == null)
        {
            rec = new AccelRecord { NodeName = nodeName, StartTime = _sessionStart };
            _cfg.AccelRecords.Insert(0, rec);
        }
        else
        {
            _cfg.AccelRecords.Remove(rec);
            rec.StartTime = _sessionStart;
            _cfg.AccelRecords.Insert(0, rec);
        }

        _cfg.LastAccelNode = nodeName;
        SaveConfig();
        RefreshHistoryList();
        UpdateSessionHistoryRow();
    }

    /// <summary>把当前会话的时长和流量实时同步到历史记录里的对应行</summary>
    private void UpdateSessionHistoryRow()
    {
        if (string.IsNullOrEmpty(_sessionNode)) return;
        var rec = _cfg.AccelRecords.FirstOrDefault(x => x.NodeName == _sessionNode);
        if (rec == null) return;

        var curUp = Interlocked.Read(ref _sessionUp);
        var curDown = Interlocked.Read(ref _sessionDown);
        var curDur = (int)Math.Max(0, (DateTime.Now - _sessionStart).TotalSeconds);

        rec.SessionUploadBytes = curUp;
        rec.SessionDownloadBytes = curDown;
        rec.SessionDurationSeconds = curDur;
        // 累计 = 会话基线 + 本次会话；直接写成“本次值”就是旧版那个
        // “累计流量每加速一次就被清空”的 bug。
        rec.UploadBytes = _sessionBaseUp + curUp;
        rec.DownloadBytes = _sessionBaseDown + curDown;
        rec.DurationSeconds = _sessionBaseDur + curDur;

        foreach (ListViewItem it in _lstHistory.Items)
        {
            if (!ReferenceEquals(it.Tag, rec)) continue;
            // 列索引：0=节点 1=时长/流量 2=总时长/总流量 3=备注
            it.SubItems[1].Text = rec.SessionText;
            it.SubItems[2].Text = rec.TotalText;
            break;
        }
    }

    /// <summary>刷新订阅列表（脱敏显示）</summary>
    private void RefreshSubList()
    {
        RebuildFilterCombo();
        _suppressSubCheck = true;
        try
        {
            // 节点数：内存优先，缺失时从本地缓存解析一次（不联网，重启后也能直接显示）
            Dictionary<string, string>? cache = null;
            foreach (var u in _cfg.SubscriptionUrls)
            {
                if (_subNodeCounts.ContainsKey(u)) continue;
                cache ??= LoadSubCache();
                if (cache.TryGetValue(u, out var content) && !string.IsNullOrEmpty(content))
                {
                    var (parsed, _) = SubscriptionParser.Parse(content);
                    _subNodeCounts[u] = parsed.Count;
                }
            }

            _lstSubs.BeginUpdate();
            try
            {
                _lstSubs.Items.Clear();
                var liveKey = _trafficCts != null ? ResolveTrafficKey(_sessionNode) : null;
                foreach (var url in _cfg.SubscriptionUrls)
                {
                    var enabled = !_cfg.DisabledSubs.Contains(url);
                    // 有备注显示备注，没备注显示脱敏链接；悬停可看脱敏链接
                    var lvi = new ListViewItem(SubListName(url)) { Tag = url, Checked = enabled, ToolTipText = MaskUrl(url) };
                    var hasCache = _subNodeCounts.ContainsKey(url);
                    lvi.SubItems.Add(hasCache ? $"{_subNodeCounts[url]} 个" : "未拉取");
                    lvi.SubItems.Add(enabled ? "启用" : "已禁用");
                    lvi.SubItems.Add(TrafficTextOf(url, live: url == liveKey));
                    _lstSubs.Items.Add(lvi);
                }
            }
            finally { _lstSubs.EndUpdate(); }
            UpdateSubTrafficTotal();
        }
        finally { _suppressSubCheck = false; }
    }

    /// <summary>节点归属的订阅 key（找不到映射时归到手动节点汇总）</summary>
    private string ResolveTrafficKey(string? nodeName)
    {
        if (string.IsNullOrEmpty(nodeName)) return ManualTrafficKey;
        if (_cfg.NodeSubMap.TryGetValue(nodeName, out var url) && !string.IsNullOrEmpty(url)) return url;
        return ManualTrafficKey;
    }

    /// <summary>某个订阅（或手动节点汇总）的累计流量文本；live=true 时叠加本次正在跑的会话</summary>
    private string TrafficTextOf(string key, bool live)
    {
        long up = 0, down = 0;
        int dur = 0;
        if (_cfg.SubTraffic.TryGetValue(key, out var stat))
        {
            up = stat.UploadBytes;
            down = stat.DownloadBytes;
            dur = stat.DurationSeconds;
        }
        if (live)
        {
            up += Interlocked.Read(ref _sessionUp);
            down += Interlocked.Read(ref _sessionDown);
            dur += (int)Math.Max(0, (DateTime.Now - _sessionStart).TotalSeconds);
        }
        if (up == 0 && down == 0 && dur == 0) return "-";
        // 与手动节点 / 加速记录完全一致的格式：2h15m 1.2M/3.4M
        return $"{AccelRecord.FormatDuration(dur)} {AccelRecord.FormatBytesShort(up)}/{AccelRecord.FormatBytesShort(down)}";
    }

    /// <summary>刷新订阅列表顶部的合计流量</summary>
    private void UpdateSubTrafficTotal()
    {
        if (_lblSubTraffic == null || _lblSubTraffic.IsDisposed) return;
        long up = 0, down = 0;
        foreach (var s in _cfg.SubTraffic.Values)
        {
            up += s.UploadBytes;
            down += s.DownloadBytes;
        }
        if (_trafficCts != null)
        {
            up += Interlocked.Read(ref _sessionUp);
            down += Interlocked.Read(ref _sessionDown);
        }
        _lblSubTraffic.Text = $"合计 ↑ {AccelRecord.FormatBytes(up)}  ↓ {AccelRecord.FormatBytes(down)}";
    }

    /// <summary>加速中每秒只改“累计流量”列，不重建列表（避免勾选/选中抖动）</summary>
    private void UpdateSubTrafficLiveRows()
    {
        if (_lstSubs == null || _lstSubs.IsDisposed) return;
        var liveKey = ResolveTrafficKey(_sessionNode);
        foreach (ListViewItem it in _lstSubs.Items)
        {
            if (it.Tag is not string url || it.SubItems.Count < 4) continue;
            it.SubItems[3].Text = TrafficTextOf(url, live: url == liveKey);
        }
        UpdateSubTrafficTotal();
    }

    /// <summary>手动清空累计流量统计</summary>
    private void BtnClearTraffic_Click(object? sender, EventArgs e)
    {
        if (MessageBox.Show("确定清空所有订阅/节点的累计流量统计？\n\n只清空这里的累计值，加速记录里的单次流量不受影响。",
            "清空流量统计", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

        _cfg.SubTraffic.Clear();
        _cfg.TrafficLastClear = DateTime.Now;
        SaveConfig();
        RefreshSubList();
        RefreshBaseStatus();
    }

    /// <summary>自动清空下拉框：none / daily / weekly / monthly</summary>
    private void CmbTrafficClear_Changed(object? sender, EventArgs e)
    {
        if (_suppressTrafficClearUi) return;
        _cfg.TrafficAutoClear = _cmbTrafficClear.SelectedIndex switch
        {
            1 => "daily",
            2 => "weekly",
            3 => "monthly",
            _ => "none"
        };
        // 开始计时：从当前时间算，不会因为刚选就立刻清空
        _cfg.TrafficLastClear = DateTime.Now;
        SaveConfig();
        RefreshBaseStatus();
    }

    /// <summary>到周期就清空累计流量（由 1 分钟定时器和启动时调用）</summary>
    private void ApplyTrafficAutoClear()
    {
        if (_cfg.TrafficAutoClear == "none") return;
        var last = _cfg.TrafficLastClear;
        if (last == null)
        {
            _cfg.TrafficLastClear = DateTime.Now;
            SaveConfig();
            return;
        }
        var due = _cfg.TrafficAutoClear switch
        {
            "daily" => last.Value.Date.AddDays(1),
            "weekly" => last.Value.Date.AddDays(7),
            "monthly" => new DateTime(last.Value.Year, last.Value.Month, 1).AddMonths(1),
            _ => DateTime.MaxValue
        };
        if (DateTime.Now < due) return;

        _cfg.SubTraffic.Clear();
        _cfg.TrafficLastClear = DateTime.Now;
        SaveConfig();
        RefreshSubList();
        RefreshBaseStatus();
    }

    /// <summary>勾选/取消订阅：直接用本地缓存刷新节点列表，不联网</summary>
    private void LstSubs_ItemChecked(object? sender, ItemCheckedEventArgs e)
    {
        if (_suppressSubCheck) return;
        if (e.Item.Tag is not string url) return;

        // 重建列表时设置 Checked 也会触发本事件；状态与配置一致则忽略，避免重复/递归
        if (e.Item.Checked == !_cfg.DisabledSubs.Contains(url)) return;

        if (e.Item.Checked)
            _cfg.DisabledSubs.Remove(url);
        else if (!_cfg.DisabledSubs.Contains(url))
            _cfg.DisabledSubs.Add(url);
        SaveConfig();

        var enabledNow = e.Item.Checked;
        // 关键：不能在本事件里同步 Items.Clear() 重建 ListView，否则会抛“未经处理的异常”。
        // 延迟到事件返回后的消息循环再重建（此处只捕获值类型/字符串，不引用 e.Item）。
        BeginInvoke(new Action(() =>
        {
            if (IsDisposed) return;
            RebuildNodesFromCache();

            if (enabledNow)
            {
                var hasCache = LoadSubCache().TryGetValue(url, out var c) && !string.IsNullOrEmpty(c);
                RefreshBaseStatus();
            }
            else
            {
                RefreshBaseStatus();
            }
        }));
    }

    /// <summary>复制选中订阅的原始链接</summary>
    private void CopySelectedSub()
    {
        if (_lstSubs.SelectedItems.Count == 0) return;
        if (_lstSubs.SelectedItems[0].Tag is not string raw) return;
        try
        {
            Clipboard.SetText(raw);
            RefreshBaseStatus();
        }
        catch { }
    }

    private void BtnAddSub_Click(object? sender, EventArgs e)
    {
        var url = _txtNewSub.Text.Trim();
        if (string.IsNullOrWhiteSpace(url))
        {
            MessageBox.Show("请先粘贴订阅链接", "添加订阅");
            return;
        }
        if (!url.StartsWith("http://") && !url.StartsWith("https://"))
        {
            MessageBox.Show("订阅链接要以 http:// 或 https:// 开头", "添加订阅");
            return;
        }
        if (_cfg.SubscriptionUrls.Contains(url))
        {
            MessageBox.Show("这个订阅已经添加过了", "添加订阅");
            return;
        }

        // 可选备注：留空则订阅列表显示脱敏链接；取消则放弃本次添加
        var note = Prompt.ShowDialog(
            "给这个订阅起个备注（可留空，留空则直接显示脱敏链接）:\n\n" + MaskUrl(url),
            "添加订阅");
        if (note == null) return;
        note = CleanSubNote(note);

        _cfg.SubscriptionUrls.Add(url);
        if (note.Length > 0) _cfg.SubNotes[url] = note;
        _txtNewSub.Clear();
        SaveConfig();
        RefreshSubList();
        RefreshNodeCombo();
        // 新订阅没有本地数据，这里不自动联网（避免消耗机场每日次数），由用户手动刷新
        RefreshBaseStatus();
    }

    /// <summary>编辑选中订阅的备注（留空 = 恢复为显示脱敏链接）</summary>
    private void EditSubNote()
    {
        if (_lstSubs.SelectedItems.Count == 0)
        {
            MessageBox.Show("请先在订阅列表里选中一个订阅", "编辑备注");
            return;
        }
        if (_lstSubs.SelectedItems[0].Tag is not string url) return;

        var current = _cfg.SubNotes.TryGetValue(url, out var n) ? n : "";
        var note = Prompt.ShowDialog(
            "备注（留空 = 显示脱敏链接）:\n\n" + MaskUrl(url),
            "编辑订阅备注", current);
        if (note == null) return;

        note = CleanSubNote(note);
        if (note.Length == 0) _cfg.SubNotes.Remove(url);
        else _cfg.SubNotes[url] = note;
        SaveConfig();
        RefreshSubList();
        RefreshNodeCombo();
        RefreshBaseStatus();
    }

    /// <summary>备注清洗：去首尾空白、换行变空格、限制长度（避免把节点列表撑坏）</summary>
    private static string CleanSubNote(string note)
    {
        var s = (note ?? "").Replace("\r", " ").Replace("\n", " ").Trim();
        while (s.Contains("  ")) s = s.Replace("  ", " ");
        return s.Length > 30 ? s[..30] : s;
    }

    private void BtnDelSub_Click(object? sender, EventArgs e)
    {
        if (_lstSubs.SelectedItems.Count == 0)
        {
            MessageBox.Show("请先选中要删除的订阅", "删除订阅");
            return;
        }
        var targets = _lstSubs.SelectedItems.Cast<ListViewItem>()
            .Select(i => i.Tag as string).Where(u => u != null).Cast<string>().ToList();
        if (targets.Count == 0) return;

        if (MessageBox.Show($"确定删除选中的 {targets.Count} 个订阅？\n\n删除后该订阅拉取的节点也会从列表移除。",
            "删除订阅", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

        foreach (var t in targets)
        {
            _cfg.SubscriptionUrls.Remove(t);
            _subNodeCounts.Remove(t);
            _cfg.SubNodeCounts.Remove(t);
            _cfg.DisabledSubs.Remove(t);
            _cfg.SubNotes.Remove(t);
            // 删掉的订阅不再显示在列表里，其流量也一并从合计中移除
            _cfg.SubTraffic.Remove(t);
            foreach (var name in _cfg.NodeSubMap.Where(kv => kv.Value == t).Select(kv => kv.Key).ToList())
                _cfg.NodeSubMap.Remove(name);
        }
        SaveConfig();
        // 删除订阅只需从本地缓存重建，不再联网重拉剩余订阅
        RebuildNodesFromCache();
        RefreshBaseStatus();
    }

    private void RefreshManualList()
    {
        _lstManualNodes.BeginUpdate();
        try
        {
            _lstManualNodes.Items.Clear();
            // 累计数据直接取加速记录里的那条（同一份数据源，两边永远一致）
            var byName = _cfg.AccelRecords
                .GroupBy(r => r.NodeName)
                .ToDictionary(g => g.Key, g => g.First());

            foreach (var link in _cfg.ManualNodes)
            {
                var node = NodeParser.Parse(link);
                var name = node?.Name ?? "（无法解析的链接）";
                var note = _cfg.ManualNodeNotes.TryGetValue(link, out var nt) ? nt : "";
                var disp = string.IsNullOrEmpty(note) ? name : $"[{note}] {name}";
                var lvi = new ListViewItem(disp, FlagImageIndex(node?.Region)) { Tag = link };
                lvi.SubItems.Add(node != null ? NodeInfo.RegionText(node.Region) : "-");
                lvi.SubItems.Add(node?.Type ?? "-");
                // 与历史记录的“总时长 / 总流量”完全一致（同格式、同数据）
                var rec = byName.GetValueOrDefault(name);
                lvi.SubItems.Add(rec != null ? rec.TotalText : "-");
                _lstManualNodes.Items.Add(lvi);
            }
        }
        finally { _lstManualNodes.EndUpdate(); }

        // 手动节点变更（改名 / 改备注 / 删除）也会影响加速记录的显示名和备注，
        // 所以这里顺带刷一次历史列表 —— 否则改完备注历史记录还是旧内容。
        RefreshHistoryList();
    }

    /// <summary>手动节点右键菜单：复制 / 编辑 / 备注 / 删除</summary>
    private void LstManualNodes_MouseUp(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Right) return;
        var it = _lstManualNodes.GetItemAt(e.X, e.Y);
        if (it == null) return;
        it.Selected = true;
        it.Focused = true;

        var menu = new ContextMenuStrip();
        menu.Items.Add("📋 复制链接", null, (_, _) => CopySelectedManualNode());
        menu.Items.Add("✏ 编辑链接", null, (_, _) => EditManualNode(it));
        menu.Items.Add("🏷 备注", null, (_, _) => EditManualNodeNote(it));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("🗑 删除", null, (_, _) => DeleteManualNode(it));
        menu.Show(_lstManualNodes, e.Location);
    }

    private void EditManualNode(ListViewItem it)
    {
        if (it.Tag is not string oldLink) return;
        var node = NodeParser.Parse(oldLink);
        if (node == null)
        {
            MessageBox.Show("原链接无法解析，无法用字段编辑。请用「粘贴链接」方式重新添加。", "无法编辑",
                MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        using var dlg = new NodeEditForm(node);
        if (dlg.ShowDialog() != DialogResult.OK) return;

        var newLink = NodeLinkBuilder.Build(dlg.Node);
        if (newLink == null)
        {
            MessageBox.Show("该协议不支持字段编辑，请用粘贴链接方式", "无法生成链接");
            return;
        }
        if (newLink == oldLink) return;

        var idx = _cfg.ManualNodes.IndexOf(oldLink);
        if (idx < 0) return;
        _cfg.ManualNodes[idx] = newLink;
        // 备注跟着链接走
        if (_cfg.ManualNodeNotes.TryGetValue(oldLink, out var note))
        {
            _cfg.ManualNodeNotes.Remove(oldLink);
            _cfg.ManualNodeNotes[newLink] = note;
        }
        // 节点名可能被改了：加速记录 / 测速结果 / 订阅映射 / 自签名单
        // 全都是以节点名为主键的，不迁移的话历史记录还是旧名字、备注也反查不到。
        _cfg.MigrateNodeName(node.Name, dlg.Node.Name);

        SaveConfig();
        RefreshManualList();
        RebuildNodesFromCache();
        RefreshBaseStatus();
    }

    private void EditManualNodeNote(ListViewItem it)
    {
        if (it.Tag is not string link) return;
        var cur = _cfg.ManualNodeNotes.TryGetValue(link, out var n) ? n : "";
        var note = Prompt.ShowDialog("给这个手动节点起个备注（留空 = 清除）：", "节点备注", cur);
        if (note == null) return;
        note = note.Trim();
        if (note.Length == 0) _cfg.ManualNodeNotes.Remove(link);
        else _cfg.ManualNodeNotes[link] = note;
        SaveConfig();
        RefreshManualList();
        RefreshBaseStatus();
    }

    private void DeleteManualNode(ListViewItem it)
    {
        if (it.Tag is not string link) return;
        if (MessageBox.Show("确定删除这个手动节点？\n\n它的加速记录（总时长 / 总流量）也会一并清空。", "删除手动节点", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        // 先取节点名：删掉链接后就解析不出来了，记录也找不到
        var nodeName = NodeParser.Parse(link)?.Name;
        _cfg.ManualNodes.Remove(link);
        _cfg.ManualNodeNotes.Remove(link);
        _cfg.RemoveNodeData(nodeName);      // 加速记录 / 测速结果 / 映射全部清掉
        SaveConfig();
        RefreshManualList();
        RebuildNodesFromCache();
        RefreshBaseStatus();
    }

    /// <summary>复制选中的手动节点原始链接</summary>
    private void CopySelectedManualNode()
    {
        if (_lstManualNodes.SelectedItems.Count == 0) return;
        if (_lstManualNodes.SelectedItems[0].Tag is not string raw) return;
        try
        {
            Clipboard.SetText(raw);
            RefreshBaseStatus();
        }
        catch { }
    }

    // ---------- 事件 ----------
    private bool _starting;          // 防重入：启动/停止过程中忽略重复点击
    private bool _suppressItemCheck; // 重建列表时抑制勾选事件
    private bool _suppressNodeChange; // 重建节点下拉框时抑制切换事件
    private bool _applyingConfig;    // 防重入：配置热更新中
    private bool _pendingConfigApply; // 热更新中又有勾选变化 → 结束后再应用一次

    /// <summary>勾选变化：加速中也立即生效（可随时加选 / 取消项目），热更新配置</summary>
    private void LstItems_ItemCheck(object? sender, ItemCheckEventArgs e)
    {
        if (_suppressItemCheck) return;

        // 加速中取消的是最后一个勾选项目：
        // 不允许变成“没规则但 TUN 还开着的直连状态”（那等同于关加速）。
        // 弹框确认：是 = 停止加速并取消勾选；否 = 保留勾选。
        if (_mihomo?.IsRunning == true &&
            e.CurrentValue == CheckState.Checked &&
            e.NewValue == CheckState.Unchecked)
        {
            // 统计除当前项外还有几项处于勾选（不依赖 CheckedItems 在事件中的新旧状态）
            int otherChecked = 0;
            for (int i = 0; i < _lstItems.Items.Count; i++)
            {
                if (i == e.Index) continue;
                if (_lstItems.Items[i].Checked) otherChecked++;
            }
            if (otherChecked == 0)
            {
                var r = MessageBox.Show(
                    "这是最后一个正在加速的项目。\n\n" +
                    "取消它就是不再加速了。\n\n" +
                    "【是】停止加速\n【否】保留勾选，继续加速",
                    "停止加速", MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (r != DialogResult.Yes)
                {
                    e.NewValue = CheckState.Checked;
                    return;
                }
            }
        }

        // 等 ListView 真正更新完勾选状态后再同步
        BeginInvoke(new Action(async () =>
        {
            SyncSelectedItemsFromUi();
            SaveConfig();
            UpdateCheckedStatus();
            if (_mihomo?.IsRunning == true)
            {
                if (_cfg.SelectedItems.Count == 0)
                {
                    // 最后一个项目被取消：直接停止加速（不热重载成全部直连）
                    _btnStart.Enabled = false;
                    try { StopAcceleration(); }
                    finally
                    {
                        _btnStart.Enabled = true;
                        UpdateStartButtonText();
                    }
                }
                else
                {
                    await ApplyConfigChangeAsync();
                }
            }
        }));
    }

    /// <summary>
    /// 停止加速：停内核、记录会话、标记连接页断开、恢复按钮/状态/高亮。
    /// 调用方负责按钮禁用与防重入（_starting）。
    /// </summary>
    private void StopAcceleration()
    {
        if (_mihomo == null) return;
        RefreshBaseStatus();
        _mihomo.Stop();
        _mihomo = null;
        // 内核一停，所有经 TUN 的连接都已断开：连接页立刻标记（保留历史）
        try
        {
            _connMonitor?.MarkAllInactive();
            _connMonitor?.SaveHistory();
            if (_tabs?.SelectedIndex == 2) RefreshConnectionList();
        }
        catch { }
        RecordSession(_sessionNode);
        _sessionNode = "";
        _lblTraffic.Text = "未加速";
        _lblTraffic.ForeColor = Color.FromArgb(90, 90, 90);
        _btnStart.Text = "🚀 开始加速";
        _btnStart.BackColor = Color.FromArgb(40, 167, 69);
        RefreshBaseStatus();
        RefreshNodeHighlights();   // 取消正在加速节点的绿色高亮
    }

    /// <summary>加速中勾选/取消勾选项目 → 重新生成配置并热重载（不用重启内核）</summary>
    private async Task ApplyConfigChangeAsync()
    {
        if (_mihomo == null || !_mihomo.IsRunning) return;
        if (_applyingConfig) { _pendingConfigApply = true; return; }
        // 防御：没有任何勾选项目时绝不热重载成“全部直连”，直接停止加速
        if (_cfg.SelectedItems.Count == 0)
        {
            StopAcceleration();
            return;
        }
        _applyingConfig = true;
        try
        {
            // 用正在加速的节点，不能用节点列表选中（可能被用户点到别的）
            var nodeName = !string.IsNullOrEmpty(_sessionNode) ? _sessionNode : CurrentNode?.Name;
            File.WriteAllText(_mihomoConfigPath, ConfigGenerator.Generate(_cfg, _nodes, _items, nodeName));

            var (ok, msg) = await _mihomo.ReloadConfigAsync();
            if (!ok)
            {
                RefreshBaseStatus();
                return;
            }
            if (_mihomo == null || !_mihomo.IsRunning) return;

            await Task.Delay(400);
            if (_mihomo == null || !_mihomo.IsRunning) return;
            if (!string.IsNullOrEmpty(nodeName))
                await _mihomo.SelectNodeAsync(ConfigGenerator.MainGroupName, nodeName);
            await Task.Delay(200);
            if (_mihomo == null || !_mihomo.IsRunning) return;

            var now = await _mihomo.GetGroupNowAsync(ConfigGenerator.MainGroupName);
            if (!string.IsNullOrEmpty(now)) _sessionNode = now;   // 以内核实际节点为准
            RefreshBaseStatus();
            RefreshNodeHighlights();   // 正在加速的节点标绿
        }
        finally
        {
            _applyingConfig = false;
            if (_pendingConfigApply)
            {
                _pendingConfigApply = false;
                _ = ApplyConfigChangeAsync();
            }
        }
    }

    private async void BtnStart_Click(object? sender, EventArgs e)
    {
        if (_starting) return;

        // ---- 加速中：选了别的节点就更换，否则停止 ----
        if (_mihomo != null)
        {
            var newNode = CurrentNode?.Name;
            if (!string.IsNullOrEmpty(newNode) && newNode != _sessionNode)
            {
                await SwitchNodeAsync(newNode);
                return;
            }

            _starting = true;
            _btnStart.Enabled = false;
            try { StopAcceleration(); }
            finally
            {
                _btnStart.Enabled = true;
                _starting = false;
            }
            return;
        }

        // ---- 启动 ----
        if (_nodes.Count == 0)
        {
            MessageBox.Show("还没有节点。\n请先在【节点】页填订阅或手动节点，点【刷新订阅节点】拉取后再加速。", "无法加速");
            return;
        }
        // 没勾选任何加速项目时开 TUN 等于空转直连（等同于没加速），直接拦住
        if (_lstItems.CheckedItems.Count == 0)
        {
            MessageBox.Show("还没有勾选要加速的项目。\n\n请在【选择加速项目】里至少勾选一项再开始加速。", "无法加速");
            return;
        }

        _starting = true;
        _btnStart.Enabled = false;
        try
        {
            // TUN 模式必须管理员权限，否则网卡建不起来 → 普通程序根本不走加速
            if (_cfg.EnableTun && !IsAdministrator())
            {
                var r = MessageBox.Show(
                    "当前程序没有管理员权限，TUN 虚拟网卡无法创建。\n\n" +
                    "后果：浏览器 / 游戏等普通程序不会走加速（只有手动设了 HTTP/SOCKS 代理的程序才生效），勾选的规则等于没用。\n\n" +
                    "建议：关闭程序 → 右键 → 以管理员身份运行。\n\n" +
                    "仍要继续吗？",
                    "缺少管理员权限", MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                if (r != DialogResult.Yes) return;
            }

            SaveConfig();
            // 注意：启动时不再拉订阅，直接用当前已加载的节点列表

            // 先查端口：被其他代理软件占用时自动换一组，避免内核因 bind 失败而退出
            var (basePort, apiPort) = PickFreePorts(_cfg.MixedPort, _cfg.ApiPort);
            if (basePort != _cfg.MixedPort || apiPort != _cfg.ApiPort)
            {
                RefreshBaseStatus();
                _cfg.MixedPort = basePort;
                _cfg.ApiPort = apiPort;
                SaveConfig();
            }

            // 生成配置（把用户选中的节点放在 select 组第一位，默认就选它）
            var wantedNode = CurrentNode?.Name;
            if (string.IsNullOrEmpty(wantedNode))
                wantedNode = DefaultStartNodeName(mustExistInNodes: true);
            var yaml = ConfigGenerator.Generate(_cfg, _nodes, _items, wantedNode);
            File.WriteAllText(_mihomoConfigPath, yaml);

            // 启动内核
            _mihomo = new MihomoManager(Path.Combine(AppContext.BaseDirectory, _cfg.MihomoPath), _mihomoConfigPath, _cfg.ApiPort)
            {
                SocksPort = _cfg.MixedPort + 1
            };
            // 异步启动：配置校验也在里面（异步，不会阻塞界面）
            var (ok, msg) = await _mihomo.StartAsync();
            if (!ok)
            {
                _mihomo = null;
                MessageBox.Show(msg, "启动失败");
                return;
            }

            await Task.Delay(1200); // 等内核初始化

            // 进程可能因 TUN 权限/配置错误/端口占用而立即退出，不能静默当作成功
            if (!_mihomo.IsRunning)
            {
                var log = _mihomo.GetLogTail();
                var warn = _mihomo.StartupWarning;   // 启动前校验的提示（可能为空）
                _mihomo = null;
                RefreshBaseStatus();
                MessageBox.Show(
                    "内核启动后立即退出。\n\n" +
                    "内核日志（真正原因看这里）：\n" + log + "\n\n" +
                    (string.IsNullOrEmpty(warn) ? "" : "启动前配置校验提示：\n" + warn + "\n\n") +
                    "常见原因：\n" +
                    "· 启用 TUN 需要以管理员身份运行本程序\n" +
                    "· 端口被其他代理软件占用（已自动避让，仍失败可改 config.json 里的 MixedPort）\n" +
                    "· 节点参数不完整（缺 uuid/password 等）", "启动失败");
                return;
            }

            // 校验 TUN 网卡是否真的建起来了（非管理员时 mihomo 会继续跑，但 TUN 静默失效）
            if (_cfg.EnableTun)
            {
                await Task.Delay(1200);
                if (!TunAdapterExists())
                {
                    _mihomo.Stop();
                    _mihomo = null;
                    RefreshBaseStatus();
                    MessageBox.Show(
                        "TUN 虚拟网卡没有创建成功，加速无法接管普通程序的流量。\n\n" +
                        "请关闭程序 → 右键 → 以管理员身份运行。\n\n" +
                        "仅代理模式仍可用：HTTP 127.0.0.1:" + _cfg.MixedPort + "  /  SOCKS5 127.0.0.1:" + (_cfg.MixedPort + 1),
                        "TUN 未生效");
                    return;
                }
            }

            // 切换选中节点，并校验真的切过去了（防止静默跑到自动选择/其他节点）
            if (!string.IsNullOrEmpty(wantedNode))
            {
                var (sok, smsg) = await _mihomo.SelectNodeAsync(ConfigGenerator.MainGroupName, wantedNode);
                await Task.Delay(400);
                var now = await _mihomo.GetGroupNowAsync(ConfigGenerator.MainGroupName);
                if (!sok || now != wantedNode)
                {
                    _mihomo.Stop();
                    _mihomo = null;
                    RefreshBaseStatus();
                    MessageBox.Show(
                        "节点切换校验未通过，为避免走错节点已停止加速。\n\n" +
                        $"期望节点: {wantedNode}\n" +
                        $"实际节点: {now ?? "未知"}\n" +
                        $"API 返回: {smsg}",
                        "节点切换失败");
                    return;
                }
            }

            // 开始加速时不再做 UDP 自检：所有测试都集中在三个测速按钮里，
            // 加速动作本身保持“点了就走”，不再被弹窗拦住。
            _sessionNode = wantedNode ?? "";
            StartTrafficMonitor();
            TouchRecord(_sessionNode);   // 新运行的节点立即进入记录第一位，流量实时同步

            _lblTraffic.ForeColor = Color.FromArgb(0, 120, 0);
            _btnStart.Text = "⏹ 停止加速";
            _btnStart.BackColor = Color.FromArgb(220, 53, 69);
            RefreshBaseStatus();
            RefreshNodeHighlights();   // 正在加速的节点标绿
        }
        finally
        {
            _btnStart.Enabled = true;
            _starting = false;
        }
    }

    // 测速运行态：三个测试共用，_testCts != null 表示正在测速（此时单击按钮 = 停止）
    private CancellationTokenSource? _testCts;
    /// <summary>
    /// 测速轮次。每开始一轮 +1；回调只在"自己这一轮"仍是最新时才允许更新状态栏。
    /// 必要性：进度/结果是后台线程通过 BeginInvoke 排队更新的，
    /// 测速结束后这些排队的更新才会执行，会把"已停止/已完成"覆盖回"测速中 x/y"。
    /// </summary>
    private int _testRunId;
    private Button? _spinBtn;
    private System.Windows.Forms.Timer? _spinTimer;
    private int _spinFrame;
    private enum TestKind { TcpReach, RealConnect, Udp }

    /// <summary>确定测速目标：all=true 全部节点；否则只当前选中节点。返回 null 表示无目标</summary>
    private List<NodeInfo>? SelectTargets(bool all, bool auto)
    {
        if (_nodes.Count == 0)
        {
            if (!auto) MessageBox.Show("还没有节点，请先在【节点】页添加订阅或手动节点", "测速");
            return null;
        }
        if (all)
        {
            // 测速只测“当前列表显示的内容”（搜索 + 订阅筛选后的节点），不再默认测全部
            var visible = VisibleNodes();
            if (visible.Count == 0)
            {
                if (!auto)
                    MessageBox.Show(HasNodeFilter
                        ? "当前筛选条件下没有节点，请调整搜索关键字或订阅筛选"
                        : "还没有节点，请先在【节点】页添加订阅或手动节点", "测速");
                return null;
            }
            return visible;
        }

        // 单选测一个，多选测多个（Ctrl/Shift 多选）
        var selected = _lstNodes.SelectedItems.Cast<ListViewItem>()
            .Select(i => i.Tag as NodeInfo)
            .Where(n => n != null)
            .Cast<NodeInfo>()
            .ToList();
        if (selected.Count > 0) return selected;

        if (!auto) MessageBox.Show("请先在节点列表里选中节点（Ctrl / Shift 可多选）", "测速");
        return null;
    }

    private Task RunTcpSpeedTestAsync(bool all, bool auto = false) => RunTestAsync(TestKind.RealConnect, all, auto);

    /// <summary>
    /// 统一测速入口：正在测速时再单击 = 停止；否则开始。
    /// 三个测试共用一套状态、红色转圈动画和取消机制；结果“测出一个显示一个”。
    /// </summary>
    private async Task RunTestAsync(TestKind kind, bool all, bool auto)
    {
        // 正在测速 → 单击按钮 = 停止
        if (_testCts != null)
        {
            try { _testCts.Cancel(); } catch { }
            return;
        }

        var targets = SelectTargets(all, auto);
        if (targets == null) return;

        string? kernel = null;
        if (kind != TestKind.TcpReach)
        {
            kernel = Path.Combine(AppContext.BaseDirectory, _cfg.MihomoPath);
            if (!File.Exists(kernel))
            {
                SafeStatus("状态: 未找到 mihomo 内核，无法测速");
                if (!auto) MessageBox.Show($"未找到内核: {kernel}", "测速");
                return;
            }
        }

        // 只有手动节点（自己搭的机器，自签证书概率高）才允许“证书失败后放宽复测”。
        // 机场订阅节点证书正常，第一轮失败多半是节点挂了或网络抖动；
        // 对它们复测会把大批正常节点误标成“自签证书”（已发生过一次，误标 160+ 个）。
        var manualNames = _cfg.ManualNodes
            .Select(l => NodeParser.Parse(l)?.Name)
            .Where(n => !string.IsNullOrEmpty(n))
            .Select(n => n!)
            .ToHashSet();

        var title = kind switch { TestKind.TcpReach => "TCP 连通", TestKind.RealConnect => "真连接", _ => "UDP" };
        var btn = ButtonOf(kind);
        _testCts = new CancellationTokenSource();
        var ct = _testCts.Token;
        var runId = ++_testRunId;   // 本轮编号，用于丢弃过期回调
        StartSpin(btn, btn.Text);

        // 已测节点数：外层声明，供停止/异常分支显示真实进度
        int doneCount = 0;

        try
        {
            SafeStatus($"状态: {title}测速中（{targets.Count} 个节点，单击按钮停止）...");

            // 增量显示：每个节点一出结果就刷新那一行
            void Apply(NodeInfo n, NodeProbe.ProbeResult r)
            {
                switch (kind)
                {
                    case TestKind.TcpReach:
                        if (r.NotApplicable) { n.ReachTested = false; n.ReachMs = -1; n.ReachNote = ""; }
                        else { n.ReachTested = true; n.ReachMs = r.Ok ? r.DelayMs : 0; n.ReachNote = r.Ok ? "" : r.Message; }
                        break;
                    case TestKind.RealConnect:
                        n.Tested = true;
                        n.DelayMs = r.Ok ? r.DelayMs : 0;
                        n.DelayMethod = r.Ok ? r.Method : "";
                        n.DelayJitterMs = r.Ok ? r.JitterMs : -1;
                        break;
                    default:
                        n.UdpTested = true;
                        n.UdpDelayMs = r.Ok ? r.DelayMs : 0;
                        n.UdpJitterMs = r.Ok ? r.JitterMs : -1;
                        n.UdpLossPercent = r.LossPercent;
                        n.UdpNote = r.Message;
                        break;
                }
                UpdateNodeRow(n);
                // 这个节点测完了 → 取消它的“正在测”高亮
                if (!string.IsNullOrEmpty(_testingNodeName) && _testingNodeName == n.Name)
                {
                    _testingNodeName = "";
                    RefreshNodeHighlights();
                }
            }
            // 不能用 IsTested 统计已测数：启动时会从 config 恢复历史测速结果，
            // 那些节点一进来就是 Tested=true，会把"已测"数虚报成满额。
            // i = 正在测第几个（1-based），total = 总数
            void Progress(int i, int total, string nodeName)
            {
                // 已经请求停止，或这一轮已经不是最新的：不要写"测速中 x/y"，
                // 否则会把"已停止"覆盖回去（这些回调是排队执行的，会晚到）
                if (ct.IsCancellationRequested || runId != _testRunId) return;
                // 正在测的节点高亮（黄色），测完在 Apply 里取消
                _testingNodeName = nodeName;
                RefreshNodeHighlights();
                // 带上正在测的节点名：每个节点要 1~3 秒，只显示数字会像卡死了
                var shortName = nodeName.Length > 24 ? nodeName[..24] + "…" : nodeName;
                SafeStatus($"状态: {title}测速中 {i}/{total} · {shortName}（单击按钮停止）...");
            }

            // 内核启动/就绪等阶段性提示（避免启动那几秒看起来像卡死）
            void Status(string msg)
            {
                if (ct.IsCancellationRequested || runId != _testRunId) return;
                SafeStatus($"状态: {title}{msg}（单击按钮停止）...");
            }

            string? err = null;
            switch (kind)
            {
                case TestKind.TcpReach:
                    await NodeProbe.TestAllNodesReachAsync(targets, (n, r) =>
                    {
                        Apply(n, r);
                        if (!r.NotApplicable) Interlocked.Increment(ref doneCount);
                    }, 16, Progress, ct);
                    break;
                case TestKind.RealConnect:
                    err = await NodeProbe.TestAllNodesTcpAsync(targets, kernel!, AppContext.BaseDirectory,
                        (n, r) => { Apply(n, r); if (!r.IsCertRetest) Interlocked.Increment(ref doneCount); }, Progress, ct, Status, manualNames);
                    break;
                default:
                    err = await NodeProbe.TestAllNodesUdpAsync(targets, kernel!, AppContext.BaseDirectory,
                        (n, r) => { Apply(n, r); if (!r.IsCertRetest) Interlocked.Increment(ref doneCount); }, Progress, ct, Status, manualNames);
                    break;
            }

            if (ct.IsCancellationRequested)
            {
                SafeStatus($"状态: {title}测速已停止（已测 {doneCount}/{targets.Count}）");
                return;
            }
            if (err != null)
            {
                SafeStatus($"状态: {title}测速失败  ·  {err}");
                var logPath = LogSpeedTestError(title, err);
                if (!auto)
                {
                    // 用可复制的对话框而不是 MessageBox：
                    // MessageBox 的文字选不中、复制不了，出问题时用户没法把细节发出来，
                    // 只能靠猜（已经因此排查过好几轮）。
                    ShowCopyableError($"测速失败（{title}）",
                        err + "\n\n—— 以上内容已写入日志 ——\n" + logPath);
                }
                return;
            }

            if (_sortColumn >= 0) ApplySort();
            SaveSpeedResults();
            UpdateSpeedSummary();

            // 完成汇总
            if (kind == TestKind.TcpReach)
            {
                var tested = targets.Where(t => t.ReachTested).ToList();
                var okCount = tested.Count(t => t.ReachMs > 0);
                var skip = targets.Count - tested.Count;
                var tip = skip > 0 ? $"（另有 {skip} 个 UDP 协议节点不参与）" : "";
                if (okCount < tested.Count) tip += "（不通的可能是节点已失效）";
                SafeStatus($"状态: TCP 连通测试完成 · {okCount}/{tested.Count} 个节点可建连{tip}");
            }
            else if (kind == TestKind.Udp && !auto && targets.Count > 0 && targets.All(t => t.UdpTested && t.UdpDelayMs == 0))
            {
                var note = targets.Select(t => t.UdpNote).FirstOrDefault(x => !string.IsNullOrEmpty(x))
                           ?? "仅放行 DNS 等少数 UDP 端口";
                MessageBox.Show(
                    $"测了 {targets.Count} 个节点，全部不支持游戏 UDP。\n\n" +
                    $"实际检测：{note}\n\n" +
                    "检测方式是向多个公网 STUN 服务（19302/3478 等非标准端口）发 UDP 包。\n" +
                    "全部无响应说明机场只给 DNS 等少数端口放行 UDP，游戏对局的 UDP 会被丢弃，\n" +
                    "表现就是：大厅能进、匹配成功、但永远卡在加载进不去对局。\n\n" +
                    "加速器无法绕过（包在机场服务器就被丢了），请换支持 UDP 的订阅/机场。",
                    "UDP 测速结果", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (OperationCanceledException)
        {
            SafeStatus($"状态: {title}测速已停止（已测 {doneCount}/{targets.Count}）");
        }
        catch (Exception ex)
        {
            SafeStatus($"状态: {title}测速异常  ·  {ex.Message}");
            if (!auto) MessageBox.Show(ex.Message, "测速异常");
        }
        finally
        {
            // 顺序很重要：先把 _testCts 置空再复位按钮。
            // 反过来的话，按钮已显示"停止中"但 _testCts 还在，
            // 用户这时点一下会被当成"停止"，状态栏就被写回"测速中 x/y"并卡住。
            // 递增轮次：让所有还在排队中的 Progress 回调立即失效，
            // 否则它们会在"已停止/已完成"之后把状态栏改回"测速中 x/y"
            _testRunId++;

            var cts = _testCts;
            _testCts = null;
            try { cts?.Dispose(); } catch { }
            StopSpin(btn);
            // 测速结束：清掉“正在测”高亮，避免残留黄色行
            _testingNodeName = "";
            RefreshNodeHighlights();
        }
    }

    private Button ButtonOf(TestKind kind) => kind switch
    {
        TestKind.TcpReach => _btnTestReach,
        TestKind.RealConnect => _btnTestTcp,
        _ => _btnTestUdp
    };

    private static bool IsTested(TestKind kind, NodeInfo n) => kind switch
    {
        TestKind.TcpReach => n.ReachTested,
        TestKind.RealConnect => n.Tested,
        _ => n.UdpTested
    };

    /// <summary>按钮进入“测速中”：红色背景 + 转圈动画（与加速中的红色风格一致）</summary>
    private void StartSpin(Button btn, string originalText)
    {
        _spinBtn = btn;
        btn.Tag = originalText;
        btn.BackColor = Color.FromArgb(220, 53, 69);
        _spinFrame = 0;
        _spinTimer ??= new System.Windows.Forms.Timer { Interval = 150 };
        _spinTimer.Tick -= SpinTick;
        _spinTimer.Tick += SpinTick;
        _spinTimer.Start();
        SpinTick(null, EventArgs.Empty);
    }

    private void SpinTick(object? sender, EventArgs e)
    {
        if (_spinBtn == null || _spinBtn.IsDisposed) return;
        string[] frames = { "◐", "◓", "◑", "◒" };
        _spinBtn.Text = $"{frames[_spinFrame++ % frames.Length]} 停止";
    }

    /// <summary>按钮恢复原样</summary>
    private void StopSpin(Button? btn)
    {
        _spinTimer?.Stop();
        if (btn != null && !btn.IsDisposed)
        {
            btn.Text = btn.Tag as string ?? "测速";
            btn.BackColor = SystemColors.Control;
            btn.Tag = null;
        }
        _spinBtn = null;
    }

    private Task RunTcpReachTestAsync(bool all, bool auto = false) => RunTestAsync(TestKind.TcpReach, all, auto);

    private Task RunUdpSpeedTestAsync(bool all, bool auto = false) => RunTestAsync(TestKind.Udp, all, auto);

    /// <summary>把当前测速结果写进配置（下次启动直接读）</summary>
    private void SaveSpeedResults()
    {
        _cfg.TcpDelays = _nodes.Where(n => n.Tested)
            .GroupBy(n => n.Name).ToDictionary(g => g.Key, g => g.First().DelayMs);
        _cfg.UdpDelays = _nodes.Where(n => n.UdpTested)
            .GroupBy(n => n.Name).ToDictionary(g => g.Key, g => g.First().UdpDelayMs);
        _cfg.ReachDelays = _nodes.Where(n => n.ReachTested)
            .GroupBy(n => n.Name).ToDictionary(g => g.Key, g => g.First().ReachMs);
        _cfg.DelayMethods = _nodes.Where(n => n.Tested && !string.IsNullOrEmpty(n.DelayMethod))
            .GroupBy(n => n.Name).ToDictionary(g => g.Key, g => g.First().DelayMethod);
        _cfg.DelayJitters = _nodes.Where(n => n.Tested && n.DelayJitterMs > 0)
            .GroupBy(n => n.Name).ToDictionary(g => g.Key, g => g.First().DelayJitterMs);
        _cfg.UdpJitters = _nodes.Where(n => n.UdpTested && n.UdpJitterMs > 0)
            .GroupBy(n => n.Name).ToDictionary(g => g.Key, g => g.First().UdpJitterMs);
        _cfg.UdpLosses = _nodes.Where(n => n.UdpTested && n.UdpLossPercent > 0)
            .GroupBy(n => n.Name).ToDictionary(g => g.Key, g => g.First().UdpLossPercent);
        _cfg.LastSpeedTestTime = DateTime.Now;
        // 探测期间被判定为自签证书的节点：名字落盘，重启后直接带着 skip-cert-verify 起配置
        foreach (var n in _nodes)
            if (n.IsTlsProtocol && n.HasSkipCertVerify && !_cfg.SelfSignedNodes.Contains(n.Name))
                _cfg.SelfSignedNodes.Add(n.Name);
        // 清掉已经不在列表里的节点名，避免名单无限增长
        var alive = _nodes.Select(n => n.Name).ToHashSet();
        _cfg.SelfSignedNodes.RemoveAll(x => !alive.Contains(x));
        SaveConfig();
    }

    /// <summary>状态栏汇总：分别列出 TCP 和 UDP 最快的节点</summary>
    private void UpdateSpeedSummary()
    {
        var running = _mihomo?.IsRunning == true;
        var parts = new List<string> { $"状态: {(running ? "✅ 加速中" : "未连接")}", $"节点 {_nodes.Count} 个" };

        var tcpBest = _nodes.Where(n => n.Tested && n.DelayMs > 0).OrderBy(n => n.DelayMs).FirstOrDefault();
        if (tcpBest != null) parts.Add($"真连接最快 {tcpBest.Name} {tcpBest.DelayMs}ms");

        var udpBest = _nodes.Where(n => n.UdpTested && n.UdpDelayMs > 0).OrderBy(n => n.UdpDelayMs).FirstOrDefault();
        if (udpBest != null) parts.Add($"UDP 最快 {udpBest.Name} {udpBest.UdpDelayMs}ms");

        // 关键提醒：不支持游戏 UDP 的节点数（否则用户只看到一片 ✘ 不知道原因）
        var udpBad = _nodes.Count(n => n.UdpTested && n.UdpDelayMs == 0);
        if (udpBad > 0) parts.Add($"⚠ {udpBad} 个节点不支持游戏 UDP");

        if (_cfg.LastSpeedTestTime is { } t)
            parts.Add($"测速于 {t:MM-dd HH:mm}");
        else
            parts.Add("未测速（点真连接测速）");

        RefreshBaseStatus();
    }

    /// <summary>
    /// 在“当前加速内核”或“临时内核”上执行探测，所以未加速时也能测 UDP / 游戏延迟。
    /// 临时内核会先把出口切到指定节点。
    /// </summary>
    private async Task<string?> WithKernelSocksAsync(Func<int, Task> action)
    {
        if (_mihomo?.IsRunning == true)
        {
            await action(_mihomo.SocksPort);
            return null;
        }

        var kernel = Path.Combine(AppContext.BaseDirectory, _cfg.MihomoPath);
        if (!File.Exists(kernel)) return $"未找到内核: {kernel}";
        if (_nodes.Count == 0) return "没有节点，请先在【节点】页添加订阅或手动节点";

        var target = CurrentNode?.Name;
        return await NodeProbe.WithTempKernelAsync(_nodes, kernel, AppContext.BaseDirectory, async (socksPort, apiPort) =>
        {
            if (!string.IsNullOrEmpty(target))
                await NodeProbe.SelectProxyAsync(apiPort, ConfigGenerator.MainGroupName, target);
            await Task.Delay(300);
            await action(socksPort);
        });
    }

    private async void BtnAutoSelect_Click(object? sender, EventArgs e)
    {
        // 加速中：没有 url-test 自动组了，直接按已测结果选出最快节点并切过去。
        // （以前是切到「自动选择」组，但那个组会让 200 个节点每 5 分钟全测一轮）
        if (_mihomo?.IsRunning == true)
        {
            var pool2 = _nodes;
            var fastest2 = pool2.Where(n => n.UdpTested && n.UdpDelayMs > 0).OrderBy(n => n.UdpDelayMs).FirstOrDefault()
                        ?? pool2.Where(n => n.Tested && n.DelayMs > 0).OrderBy(n => n.DelayMs).FirstOrDefault();
            if (fastest2 == null)
            {
                MessageBox.Show("还没有测速结果，请先点【真连接测速】或【UDP 测速】", "自动选最快");
                return;
            }
            if (fastest2.Name != _sessionNode) await SwitchNodeAsync(fastest2.Name);
            SelectNodeInList(fastest2.Name);
            var d2 = fastest2.UdpDelayMs > 0 ? fastest2.UdpDelayMs : fastest2.DelayMs;
            MessageBox.Show($"已切换到最快的节点：{fastest2.Name}（{d2}ms）", "自动选最快");
            return;
        }

        // 未加速：在当前列表显示的节点里选（搜索/订选筛选后只在这些里选）
        // 优先按 UDP 延迟选（游戏相关），没 UDP 结果时退回 TCP
        var pool = HasNodeFilter ? VisibleNodes() : _nodes;
        if (!pool.Any(n => n.Tested || n.UdpTested))
        {
            MessageBox.Show(HasNodeFilter
                ? "当前筛选条件下没有测速结果，请先对显示的节点测速"
                : "还没有测速结果，请先点【真连接测速】或【UDP 测速】", "自动选最快");
            return;
        }

        var fastest = pool.Where(n => n.UdpTested && n.UdpDelayMs > 0).OrderBy(n => n.UdpDelayMs).FirstOrDefault();
        var basis = "UDP";
        if (fastest == null)
        {
            fastest = pool.Where(n => n.Tested && n.DelayMs > 0).OrderBy(n => n.DelayMs).FirstOrDefault();
            basis = "TCP";
        }
        if (fastest == null)
        {
            MessageBox.Show("所有节点都不可用", "自动选最快");
            return;
        }

        SelectNodeInList(fastest.Name);
        var d = basis == "UDP" ? fastest.UdpDelayMs : fastest.DelayMs;
        RefreshBaseStatus();
    }

    /// <summary>游戏连通性测试：检查进程是否运行 + 经节点访问游戏域名</summary>
    private async void BtnGameConnectivity_Click(object? sender, EventArgs e)
    {
        var games = _items.Where(i => _cfg.SelectedItems.Contains(i.Key) && i.RequireUdp).ToList();
        if (games.Count == 0)
        {
            MessageBox.Show("没有勾选需要加速的游戏（只有游戏类项目才做连通性测试）", "游戏连通性测试");
            return;
        }

        RefreshBaseStatus();
        var sb = new System.Text.StringBuilder();

        // 1. 游戏进程是否在运行
        var runningProcs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in System.Diagnostics.Process.GetProcesses())
        {
            try { runningProcs.Add(p.ProcessName + ".exe"); } catch { }
            finally { p.Dispose(); }
        }

        foreach (var g in games)
        {
            sb.AppendLine($"【{g.Icon} {g.Name}】");
            if (g.ProcessNames.Count > 0)
            {
                var running = g.ProcessNames.Where(pn => runningProcs.Contains(pn)).ToList();
                sb.AppendLine(running.Count > 0
                    ? $"  进程: ✅ 运行中（{string.Join(", ", running)}）"
                    : $"  进程: ⚠️ 未检测到（{string.Join(", ", g.ProcessNames)}）");
            }
            else sb.AppendLine("  进程: (未配置进程名)");
        }

        // 2. 经节点访问游戏域名
        sb.AppendLine();
        sb.AppendLine("经当前节点访问游戏服务域名:");
        var err = await WithKernelSocksAsync(async socksPort =>
        {
            foreach (var g in games)
            {
                var sets = g.Sets.Where(s => s.Behavior != "ipcidr").ToList();
                foreach (var set in sets)
                {
                    var path = Path.Combine(RulesCatalog.RulesDir, set.File);
                    if (!File.Exists(path)) continue;
                    var domains = File.ReadLines(path)
                        .Select(l => l.Trim())
                        .Where(l => l.StartsWith("DOMAIN-SUFFIX,"))
                        .Select(l => l.Split(',')[1])
                        .Take(2).ToList();
                    foreach (var d in domains)
                    {
                        var r = await NodeProbe.TestTcpDelay(socksPort, d, 443, 5000);
                        sb.AppendLine($"  {d}: {(r.Ok ? $"✅ {r.DelayMs}ms" : "❌ " + r.Message)}");
                    }
                }
            }
        });
        if (err != null) sb.AppendLine($"  ❌ {err}");

        sb.AppendLine();
        sb.AppendLine("注：这里测的是经节点的 TCP 连通性；游戏对战走 UDP，实际体验以游戏内显示为准。");
        MessageBox.Show(sb.ToString(), "游戏连通性测试");
        UpdateSpeedSummary();
    }

    /// <summary>【更新选中订阅】：只联网更新订阅列表里选中的订阅，成功后弹提示框</summary>
    private async void BtnRefreshSub_Click(object? sender, EventArgs e)
    {
        var urls = _lstSubs.SelectedItems.Cast<ListViewItem>()
            .Select(i => i.Tag as string)
            .Where(u => !string.IsNullOrEmpty(u))
            .Cast<string>()
            .ToList();
        if (urls.Count == 0)
        {
            MessageBox.Show("请先在订阅列表里选中要更新的订阅（可按住 Ctrl / Shift 多选）",
                "更新选中订阅");
            return;
        }
        await UpdateSubscriptionsAsync(urls, "更新选中订阅");
    }

    /// <summary>订阅右键菜单【更新此订阅】：不管勾选了几个订阅，只单独更新右键点的那个</summary>
    private async void UpdateRightClickedSubAsync()
    {
        var url = _subRightItem?.Tag as string;
        if (string.IsNullOrEmpty(url))
        {
            MessageBox.Show("请先在订阅列表里右键点击要更新的订阅", "更新此订阅");
            return;
        }
        await UpdateSubscriptionsAsync(new[] { url }, "更新此订阅");
    }

    /// <summary>
    /// 更新指定订阅（联网拉取 → 写入本地缓存 → 重建节点列表），
    /// 只拉取传入的 url，其它订阅不受影响；失败的订阅保留旧缓存并汇总提示。
    /// </summary>
    private async Task UpdateSubscriptionsAsync(IReadOnlyList<string> urls, string title)
    {
        if (urls.Count == 0) return;
        if (_updatingSubs)
        {
            MessageBox.Show("正在更新订阅，请稍候…", title);
            return;
        }

        _updatingSubs = true;
        try
        {
            RefreshBaseStatus();
            var cache = LoadSubCache();
            // 继承所有旧缓存，只覆盖本次成功的 —— 失败时不会把已有缓存冲掉
            var newCache = new Dictionary<string, string>(cache);
            var ok = new List<string>();
            var failed = new List<string>();
            var detail = new List<string>();

            var tasks = urls.Select(async url =>
            {
                try
                {
                    var content = await _http.GetStringAsync(url).ConfigureAwait(false);
                    return (url, content, (string?)null);
                }
                catch (Exception ex)
                {
                    return (url, (string?)null, ex.Message);
                }
            });
            var results = await Task.WhenAll(tasks);

            foreach (var (url, content, err) in results)
            {
                var name = SubListName(url);
                if (err != null || string.IsNullOrEmpty(content))
                {
                    var reason = err != null ? err.Replace(url, MaskUrl(url)) : "返回内容为空";
                    failed.Add(name);
                    detail.Add($"  · {name}：{reason}");
                    continue;
                }
                var (parsed, parseErr) = SubscriptionParser.Parse(content);
                if (parsed.Count == 0)
                {
                    failed.Add(name);
                    detail.Add($"  · {name}：{parseErr ?? "未解析到节点"}");
                    continue;
                }
                newCache[url] = content;
                _subNodeCounts[url] = parsed.Count;
                ok.Add(name);
            }

            SaveSubCache(newCache);
            // 重新从缓存重建节点列表/订阅列表（同时落盘节点数与映射）
            _subRightItem = null;   // 重建后旧行对象失效
            RebuildNodesFromCache();
            RefreshBaseStatus();

            var msg = new System.Text.StringBuilder();
            if (ok.Count > 0) msg.AppendLine($"✅ 已更新 {ok.Count} 个订阅：{string.Join("、", ok)}");
            if (failed.Count > 0)
            {
                msg.AppendLine($"❌ 更新失败 {failed.Count} 个：");
                msg.AppendLine(string.Join("\n", detail));
                msg.AppendLine("（失败的订阅已保留上次缓存，节点不会丢失）");
            }
            MessageBox.Show(msg.ToString().TrimEnd(), title,
                MessageBoxButtons.OK, failed.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"更新订阅出错：{ex.Message}", title, MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally { _updatingSubs = false; }
    }

    private void BtnAddNode_Click(object? sender, EventArgs e)
    {
        var raw = Prompt.ShowDialog(
            "粘贴节点分享链接（一行一个），或直接粘贴 WireGuard 配置（整段 [Interface]/[Peer]）：\n" + NodeParser.SupportedHint +
            "\n\n被折行的长链接会自动拼接；拼不回来的会告诉你具体原因。\n" +
            "支持 wireguard 的 .conf 全文；也可以用左下角【导入 .conf】按钮选文件。",
            "添加手动节点");
        if (string.IsNullOrWhiteSpace(raw)) return;

        // 直接粘贴 .conf 全文（从 WireGuard 客户端 / 文档里整段复制）按导入处理，
        // 不走链接解析——否则每一行都会被当成“缺 scheme”的残行报错。
        if (NodeParser.LooksLikeWireGuardConf(raw))
        {
            var r = ImportWireGuardConfText(raw, "WireGuard");
            FinishManualImport("添加 WireGuard 节点", r.Added, r.Dup, r.Notes);
            return;
        }

        // 折行自动拼接：从终端/聊天窗口复制长链接常被折断，
        // 直接按行解析会把半截链接判成“格式错误”然后静默丢弃（以前的真实事故）。
        var candidates = NodeParser.SplitLinks(raw);
        int added = 0, dup = 0;
        var errors = new List<string>();

        foreach (var l in candidates)
        {
            var node = NodeParser.Parse(l);
            if (node == null)
            {
                errors.Add(NodeParser.Explain(l) ?? "无法解析");
                continue;
            }
            // 同名节点会让 mihomo 直接拒绝整份配置（duplicate proxy name），必须在入口拦掉
            if (_cfg.ManualNodes.Any(x => NodeParser.Parse(x)?.Name == node.Name))
            {
                dup++;
                continue;
            }
            _cfg.ManualNodes.Add(l);
            added++;
        }

        SaveConfig();
        RefreshManualList();
        // 只重建列表，不联网、不自动测速
        RebuildNodesFromCache();

        var msg = $"已添加 {added} 个节点";
        if (dup > 0) msg += $"，{dup} 个同名节点已存在（跳过）";
        if (errors.Count > 0)
        {
            var lines = new List<string>();
            for (int i = 0; i < errors.Count && i < 5; i++) lines.Add("  · " + errors[i]);
            if (errors.Count > 5) lines.Add($"  … 另有 {errors.Count - 5} 条");
            msg += $"\n\n有 {errors.Count} 条没能识别：\n" + string.Join("\n", lines) +
                   "\n\n最常见原因是链接在复制时被截断了。" +
                   "\n请重新完整复制一整行（可先粘到记事本确认是单行、无换行）。";
        }

        MessageBox.Show(msg, errors.Count > 0 ? "添加手动节点（部分失败）" : "添加手动节点",
            MessageBoxButtons.OK, errors.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
    }

    /// <summary>手动填写节点：选协议 → 填字段 → 生成链接 → 添加</summary>
    private void BtnManualNode_Click(object? sender, EventArgs e)
    {
        using var dlg = new NodeEditForm();
        if (dlg.ShowDialog() != DialogResult.OK) return;

        var node = dlg.Node;
        var link = NodeLinkBuilder.Build(node);
        if (link == null)
        {
            MessageBox.Show("该协议不支持手动填写", "无法生成链接", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        if (_cfg.ManualNodes.Any(x => NodeParser.Parse(x)?.Name == node.Name))
        {
            MessageBox.Show($"同名节点已存在：{node.Name}", "重复节点", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _cfg.ManualNodes.Add(link);
        SaveConfig();
        RefreshManualList();
        RebuildNodesFromCache();
        MessageBox.Show($"已添加：{node.Name}", "成功");
    }

    /// <summary>
    /// 导入 WireGuard 标准客户端配置（.conf，可多选文件）。
    /// 文件导入和“粘贴链接”共用 ImportWireGuardConfText。
    /// </summary>
    private void BtnImportWgConf_Click(object? sender, EventArgs e)
    {
        using var dlg = new OpenFileDialog
        {
            Title = "选择 WireGuard 配置文件（.conf）",
            Filter = "WireGuard 配置 (*.conf;*.txt)|*.conf;*.txt|所有文件 (*.*)|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog() != DialogResult.OK) return;

        int added = 0, dup = 0;
        var notes = new List<string>();
        foreach (var file in dlg.FileNames)
        {
            string text;
            try { text = File.ReadAllText(file); }
            catch (Exception ex)
            {
                notes.Add($"{Path.GetFileName(file)}: 读取失败（{ex.Message}）");
                continue;
            }

            var r = ImportWireGuardConfText(text, Path.GetFileNameWithoutExtension(file));
            added += r.Added;
            dup += r.Dup;
            notes.AddRange(r.Notes.Select(n => $"{Path.GetFileName(file)}: {n}"));
        }

        FinishManualImport("导入 WireGuard 配置", added, dup, notes);
    }

    /// <summary>
    /// 把一段 WireGuard .conf 文本转成手动节点。
    /// 每个 [Peer] 一个节点，统一生成 wireguard:// 链接后存进 ManualNodes ——
    /// 复用现有持久化/测速/切节点链路，重启后照旧能加载。
    /// </summary>
    private (int Added, int Dup, List<string> Notes) ImportWireGuardConfText(string text, string fallbackName)
    {
        var nodes = NodeParser.ParseWireGuardConf(text, fallbackName, out var warnings);
        var notes = new List<string>(warnings);
        if (nodes.Count == 0) return (0, 0, notes);

        int added = 0, dup = 0;
        foreach (var node in nodes)
        {
            var link = NodeLinkBuilder.Build(node);
            if (link == null) { notes.Add($"{node.Name}: 生成链接失败"); continue; }

            // 同名节点会让内核拒绕整份配置（duplicate proxy name），导入时自动加序号
            var name = node.Name;
            for (int seq = 2; _cfg.ManualNodes.Any(x => NodeParser.Parse(x)?.Name == name); seq++)
            {
                if (seq > 99) break;
                name = $"{node.Name} ({seq})";
            }
            if (name != node.Name)
            {
                node.Name = name;
                link = NodeLinkBuilder.Build(node);
                if (link == null) { notes.Add($"{name}: 生成链接失败"); continue; }
            }
            if (_cfg.ManualNodes.Contains(link)) { dup++; continue; }

            _cfg.ManualNodes.Add(link);
            added++;
        }
        return (added, dup, notes);
    }

    /// <summary>手动节点导入后的统一收尾：落盘 → 刷新手动列表 + 节点列表 → 提示结果</summary>
    private void FinishManualImport(string title, int added, int dup, List<string> notes)
    {
        if (added > 0)
        {
            SaveConfig();
            RefreshManualList();
            RebuildNodesFromCache();      // 只重建列表，不联网、不自动测速
        }

        var msg = added > 0 ? $"已添加 {added} 个节点" : "没有导入任何节点";
        if (dup > 0) msg += $"，{dup} 个已存在（跳过）";
        if (notes.Count > 0)
            msg += "\n\n" + string.Join("\n", notes.Take(6).Select(n => "· " + n)) +
                   (notes.Count > 6 ? $"\n… 另有 {notes.Count - 6} 条" : "");

        MessageBox.Show(msg, title, MessageBoxButtons.OK,
            added > 0 ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }

    private void BtnDelNode_Click(object? sender, EventArgs e)
    {
        if (_lstManualNodes.SelectedItems.Count == 0)
        {
            MessageBox.Show("请先选中要删除的手动节点", "删除节点");
            return;
        }
        var idx = _lstManualNodes.SelectedItems[0].Index;
        if (idx < 0 || idx >= _cfg.ManualNodes.Count) return;
        // 先取节点名：删掉链接后就解析不出来了，记录也找不到
        var removedName = NodeParser.Parse(_cfg.ManualNodes[idx])?.Name;
        _cfg.ManualNodes.RemoveAt(idx);
        _cfg.RemoveNodeData(removedName);    // 加速记录一并清空
        SaveConfig();
        RefreshManualList();
        RebuildNodesFromCache();
    }

    private void BtnAddGame_Click(object? sender, EventArgs e)
    {
        using var dlg = new AddGameForm();
        if (dlg.ShowDialog() != DialogResult.OK) return;

        var (ok, msg) = RulesCatalog.AddCustomGame(dlg.GameKey, dlg.GameName, dlg.GameIcon, dlg.RuleContent, dlg.ImagePath, dlg.ProcessNames);
        MessageBox.Show(msg, ok ? "成功" : "失败");
        if (ok) LoadData(reloadNodes: false);
    }

    /// <summary>编辑选中的加速项（内置项也能改：进程名 / 规则 / 图标 / 图片）</summary>
    private void BtnEditGame_Click(object? sender, EventArgs e)
    {
        if (_lstItems.SelectedItems.Count == 0)
        {
            MessageBox.Show("请先在列表里选中要编辑的项目（双击也能编辑）", "编辑");
            return;
        }
        var key = _lstItems.SelectedItems[0].Tag?.ToString() ?? "";
        var item = _items.FirstOrDefault(i => i.Key == key);
        if (item == null) return;

        using var dlg = new AddGameForm(item, RulesCatalog.LoadRuleText(item));
        if (dlg.ShowDialog() != DialogResult.OK) return;

        var (ok, msg) = RulesCatalog.UpdateGame(item.Key, dlg.GameName, dlg.GameIcon,
            dlg.RuleContent, dlg.ImagePath, dlg.ProcessNames);
        MessageBox.Show(msg, ok ? "成功" : "失败");
        if (!ok) return;

        LoadData(reloadNodes: false);
        // 加速中改了规则 → 热重载，不用重启加速
        if (_mihomo?.IsRunning == true) _ = ApplyConfigChangeAsync();
    }

    private void BtnRemoveGame_Click(object? sender, EventArgs e)
    {
        if (_mihomo?.IsRunning == true)
        {
            MessageBox.Show("加速中不能删除加速项，请先停止加速", "提示");
            return;
        }
        if (_lstItems.SelectedIndices.Count == 0) return;
        var idx = _lstItems.SelectedIndices[0];
        if (idx >= _items.Count) return;
        var item = _items[idx];
        var (ok, msg) = RulesCatalog.RemoveGame(item.Key);
        MessageBox.Show(msg, ok ? "成功" : "提示");
        if (ok) LoadData(reloadNodes: false);
    }

    // ===================== 加速项列表：拖动排序 + 右键菜单 =====================

    private ListViewItem? _dragItem;

    private void LstItems_ItemDrag(object? sender, ItemDragEventArgs e)
    {
        _dragItem = e.Item as ListViewItem;
        if (_dragItem != null) _lstItems.DoDragDrop(_dragItem, DragDropEffects.Move);
    }

    private void LstItems_DragDrop(object? sender, DragEventArgs e)
    {
        if (_dragItem == null) return;
        var pt = _lstItems.PointToClient(new Point(e.X, e.Y));
        var target = _lstItems.GetItemAt(pt.X, pt.Y);
        if (target == null || ReferenceEquals(target, _dragItem)) { _dragItem = null; return; }

        var from = _dragItem.Index;
        var to = target.Index;
        _dragItem = null;
        if (from == to || from < 0 || from >= _items.Count || to < 0 || to >= _items.Count) return;

        var item = _items[from];
        _items.RemoveAt(from);
        _items.Insert(to, item);
        RulesCatalog.Save(_items);
        LoadData(reloadNodes: false);
        SelectItemRow(to);
    }

    /// <summary>右键：先选中该行，再弹菜单（编辑 / 删除 / 上移 / 下移 / 置顶）</summary>
    private void LstItems_MouseUp(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Right) return;
        var it = _lstItems.GetItemAt(e.X, e.Y);
        if (it == null) return;
        it.Selected = true;
        it.Focused = true;

        var menu = new ContextMenuStrip();
        menu.Items.Add("✏ 编辑", null, (_, _) => BtnEditGame_Click(null, EventArgs.Empty));
        menu.Items.Add("🗑 删除", null, (_, _) => BtnRemoveGame_Click(null, EventArgs.Empty));
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("⬆ 上移", null, (_, _) => MoveItem(it.Index, it.Index - 1));
        menu.Items.Add("⬇ 下移", null, (_, _) => MoveItem(it.Index, it.Index + 1));
        menu.Items.Add("⏫ 置顶", null, (_, _) => MoveItem(it.Index, 0));
        menu.Show(_lstItems, e.Location);
    }

    private void MoveItem(int from, int to)
    {
        if (from < 0 || from >= _items.Count) return;
        to = Math.Clamp(to, 0, _items.Count - 1);
        if (to == from) return;
        var item = _items[from];
        _items.RemoveAt(from);
        _items.Insert(to, item);
        RulesCatalog.Save(_items);
        LoadData(reloadNodes: false);
        SelectItemRow(to);
    }

    private void SelectItemRow(int idx)
    {
        if (idx < 0 || idx >= _lstItems.Items.Count) return;
        _lstItems.Items[idx].Selected = true;
        _lstItems.Items[idx].Focused = true;
        _lstItems.EnsureVisible(idx);
    }

    /// <summary>删除选中的节点：手动节点从配置移除；订阅节点只从当前列表隐藏（刷新/重启后重新出现）</summary>
    private void BtnDeleteNodes_Click(object? sender, EventArgs e)
    {
        if (_lstNodes.SelectedItems.Count == 0)
        {
            MessageBox.Show("请先在节点列表里选中要删除的节点（Ctrl / Shift 可多选）", "删除节点");
            return;
        }

        var targets = _lstNodes.SelectedItems.Cast<ListViewItem>()
            .Select(i => i.Tag as NodeInfo).Where(n => n != null).Cast<NodeInfo>().ToList();
        if (targets.Count == 0) return;

        var current = CurrentNode;
        if (_mihomo?.IsRunning == true && targets.Any(t => t.Name == current?.Name))
        {
            MessageBox.Show("不能删除正在使用中的节点，请先换一个节点或停止加速", "删除节点");
            return;
        }

        if (MessageBox.Show(
            $"确定从当前列表移除选中的 {targets.Count} 个节点？\n\n" +
            "· 手动节点：从配置里永久移除\n" +
            "· 订阅节点：只从当前列表隐藏，刷新订阅/重启后会重新出现（不做持久化）",
            "删除节点", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

        int manualRemoved = 0, subHidden = 0;
        foreach (var n in targets)
        {
            var idx = _cfg.ManualNodes.FindIndex(link => NodeParser.Parse(link)?.Name == n.Name);
            if (idx >= 0)
            {
                _cfg.ManualNodes.RemoveAt(idx);
                _cfg.RemoveNodeData(n.Name);     // 永久删除的手动节点：加速记录一并清空
                manualRemoved++;
            }
            else
            {
                // 订阅节点不做任何持久化：只从内存列表移除，刷新订阅/重启后自然回来
                subHidden++;
            }
        }

        _nodes.RemoveAll(n => targets.Contains(n));
        SaveConfig();
        RefreshManualList();
        RefreshNodeCombo();
        RefreshBaseStatus();
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        // 布局完成后让“节点”列吸收剩余宽度：既不出现协议列右侧空白，也不会冒出横向滚动条
        BeginInvoke(new Action(() => { FitNodeColumns(); FitHistoryColumns(); }));
    }

    /// <summary>历史记录列表也把“节点”列自适应，右侧像节点框一样留出滚动条空隙</summary>
    private void FitHistoryColumns()
    {
        if (_lstHistory.IsDisposed || _lstHistory.Columns.Count < 4) return;
        int fixedW = 0;
        for (int i = 1; i < _lstHistory.Columns.Count; i++) fixedW += _lstHistory.Columns[i].Width;
        int avail = _lstHistory.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 2;
        _lstHistory.Columns[0].Width = Math.Max(150, avail - fixedW);
    }

    /// <summary>把“节点”列宽度设成“可用宽度 - 其余固定列宽”，刚好填满列表</summary>
    private void FitNodeColumns()
    {
        if (_lstNodes.IsDisposed || _lstNodes.Columns.Count < 6) return;
        int fixedW = 0;
        for (int i = 1; i < _lstNodes.Columns.Count; i++) fixedW += _lstNodes.Columns[i].Width;
        int avail = _lstNodes.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 2;
        _lstNodes.Columns[0].Width = Math.Max(180, avail - fixedW);
    }

    /// <summary>关闭流程是否已经跑过（防止重复执行）</summary>
    private bool _closing;

    /// <summary>
    /// 节点页预热状态（只需一次）。
    ///
    /// 背景：TabControl 只为当前页创建句柄，首次切到节点页要现场创建
    /// 2 个带图标的 ListView + 一堆按钮，实测卡 569~580ms。
    ///
    /// 尝试过的方案及结果：
    ///   · 启动时 DoEvents 预热 → 切换不卡了，但启动多阻塞 691ms（用户感知“启动卡”）
    ///   · 启动时 Update() 预热 → 同样把成本转移到首次 DoEvents
    ///   · 后台线程预热 → WinForms 控件只能在创建它的线程访问，不可行
    /// 最终方案：鼠标进入 TabControl 时预热（用户要切页前几百毫秒就准备好了），
    /// 启动阶段完全不受影响。
    /// </summary>
    private bool _nodePageWarmed;

    /// <summary>提前初始化节点页，消除首次切换的卡顿（幂等，只做一次）</summary>
    private void WarmNodePage()
    {
        if (_nodePageWarmed) return;
        try
        {
            var tabs = Controls.OfType<TabControl>().FirstOrDefault();
            if (tabs == null || tabs.TabPages.Count <= 1) return;
            if (tabs.SelectedIndex == 1)
            {
                // 已经在节点页：它已经完成过首次布局/绘制，无需再切，直接标记
                _nodePageWarmed = true;
                return;
            }

            _nodePageWarmed = true;      // 只有真的要执行时才置位
            var page = tabs.TabPages[1];
            int back = tabs.SelectedIndex;
            tabs.SelectedIndex = 1;      // 切过去：触发句柄创建 + 布局 + 首次绘制
            page.Update();               // 只处理本控件重绘
            tabs.SelectedIndex = back;
            Update();                    // 把切回的帧也画完，不留残影
        }
        catch { /* 预热失败最多就是首次切换慢一拍 */ }
    }

    /// <summary>
    /// 在窗口稳定后自动预热节点页（双保险，用户不动鼠标也不卡）。
    /// 定时器延迟 800ms：此时窗口已显示、首帧已画完，一次性初始化成本
    /// 不会拖慢启动，也不会和用户的第一次点击撞在一起。
    /// </summary>
    private void ScheduleNodePageWarm()
    {
        var timer = new System.Windows.Forms.Timer { Interval = 800 };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            timer.Dispose();
            WarmNodePage();
        };
        timer.Start();
    }

    // ================= 连接监控页 =================

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    /// <summary>当前前台窗口的进程名（不含 .exe）</summary>
    private static string GetForegroundProcessName()
    {
        try
        {
            var hwnd = GetForegroundWindow();
            if (hwnd == IntPtr.Zero) return "";
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0) return "";
            using var p = System.Diagnostics.Process.GetProcessById((int)pid);
            return p.ProcessName;
        }
        catch { return ""; }
    }

    /// <summary>进程名归一：去路径、去 .exe、统一小写用于比较</summary>
    private static string BareProc(string? name)
    {
        var s = (name ?? "").Trim();
        int i = s.LastIndexOfAny(new[] { '\\', '/' });
        if (i >= 0) s = s[(i + 1)..];
        if (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) s = s[..^4];
        return s;
    }

    /// <summary>列表里显示的进程名：去路径，保留 .exe</summary>
    private static string ProcNameOf(ConnectionRecord r)
    {
        var p = (r.Process ?? "").Trim();
        if (p.Length == 0) p = (r.ProcessPath ?? "").Trim();
        if (p.Length == 0) return "-";
        int i = p.LastIndexOfAny(new[] { '\\', '/' });
        return i >= 0 ? p[(i + 1)..] : p;
    }

    private void StartConnectionMonitor()
    {
        try { _connMonitor ??= new ConnectionMonitor(); } catch { _connMonitor = null; }
        RefreshConnectionList();
        if (_connTimer != null) return;
        _connTimer = new System.Windows.Forms.Timer { Interval = 1500 };
        _connTimer.Tick += async (_, _) => await ConnectionMonitorTickAsync();
        _connTimer.Start();
    }

    /// <summary>定时轮询：加速中才拉 /connections，停止后把活动连接标为已断开</summary>
    private async Task ConnectionMonitorTickAsync()
    {
        if (_connBusy || _connMonitor == null) return;
        var running = _mihomo?.IsRunning == true;
        try
        {
            if (running)
            {
                _connBusy = true;
                await _connMonitor.PollAsync(_cfg.ApiPort);
                if (++_connSaveTick >= 5)
                {
                    _connMonitor.SaveHistory();
                    _connSaveTick = 0;
                }
            }
            else
            {
                _connMonitor.MarkAllInactive();
                if (_connMonitor.Dirty) _connMonitor.SaveHistory();
            }
        }
        catch { }
        finally { _connBusy = false; }

        if (IsDisposed) return;
        // 只有连接页可见时才重建列表（不看时也在后台收集历史）
        if (_tabs?.SelectedIndex == 2) RefreshConnectionList();
    }

    /// <summary>手动点【刷新】：立即拉一次并刷新列表</summary>
    private async Task PollConnectionsNowAsync()
    {
        try
        {
            _connMonitor ??= new ConnectionMonitor();
            if (_mihomo?.IsRunning == true)
            {
                await _connMonitor.PollAsync(_cfg.ApiPort);
                _connMonitor.SaveHistory();
            }
            else
            {
                _connMonitor.MarkAllInactive();
            }
        }
        catch { }
        RefreshConnectionList();
    }

    private void BtnClearConnHistory_Click(object? sender, EventArgs e)
    {
        if (MessageBox.Show("清空已断开的连接历史？\n（当前活动中的连接会保留）", "清空连接历史",
                MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        _connMonitor?.ClearInactive();
        _connMonitor?.SaveHistory(force: true);
        RefreshConnectionList(preserveScroll: false);
    }

    private void LstConnections_ColumnClick(object? sender, ColumnClickEventArgs e)
    {
        if (_connSortColumn == e.Column) _connSortAscending = !_connSortAscending;
        else { _connSortColumn = e.Column; _connSortAscending = true; }
        RefreshConnectionList(preserveScroll: false);
    }

    private void LstConnections_MouseUp(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Right) return;
        var it = _lstConnections.GetItemAt(e.X, e.Y);
        if (it == null) return;
        it.Selected = true;
        it.Focused = true;

        var menu = new ContextMenuStrip();
        menu.Items.Add("🔍 只显示此程序", null, (_, _) =>
        {
            if (_txtConnSearch != null) _txtConnSearch.Text = it.Text;
        });
        menu.Items.Add("🔍 只显示此目标", null, (_, _) =>
        {
            if (_txtConnSearch != null && it.SubItems.Count > 1) _txtConnSearch.Text = it.SubItems[1].Text;
        });
        menu.Items.Add("📋 复制目标", null, (_, _) =>
        {
            try { if (it.SubItems.Count > 1) Clipboard.SetText(it.SubItems[1].Text); } catch { }
        });
        menu.Items.Add("📋 复制程序名", null, (_, _) =>
        {
            try { Clipboard.SetText(it.Text); } catch { }
        });
        menu.Show(_lstConnections, e.Location);
    }

    /// <summary>按当前搜索/筛选/排序重建连接列表（preserveScroll=true 时保持滚动位置，适合定时刷新）</summary>
    private void RefreshConnectionList(bool preserveScroll = true)
    {
        if (_lstConnections == null || _lstConnections.IsDisposed) return;
        var all = _connMonitor?.GetSnapshot() ?? new List<ConnectionRecord>();
        var fg = GetForegroundProcessName();
        var text = (_txtConnSearch?.Text ?? "").Trim();
        int route = _cmbConnRoute?.SelectedIndex ?? 0;
        int state = _cmbConnState?.SelectedIndex ?? 0;
        int proto = _cmbConnProto?.SelectedIndex ?? 0;
        bool fgOnly = _chkConnFgOnly?.Checked == true;
        bool fgTop = _chkConnFgTop?.Checked == true;

        IEnumerable<ConnectionRecord> q = all;
        if (text.Length > 0)
        {
            q = q.Where(r =>
                r.Process.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                r.ProcessPath.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                r.Target.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                r.Host.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                r.DestinationIp.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                r.Chains.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                r.Rule.Contains(text, StringComparison.OrdinalIgnoreCase) ||
                r.RulePayload.Contains(text, StringComparison.OrdinalIgnoreCase));
        }
        if (route == 1) q = q.Where(r => r.IsProxy);
        else if (route == 2) q = q.Where(r => !r.IsProxy && !r.IsRejected);
        if (state == 1) q = q.Where(r => r.IsActive);
        else if (state == 2) q = q.Where(r => !r.IsActive);
        if (proto == 1) q = q.Where(r => r.Network.Equals("tcp", StringComparison.OrdinalIgnoreCase));
        else if (proto == 2) q = q.Where(r => r.Network.Equals("udp", StringComparison.OrdinalIgnoreCase));
        if (fgOnly)
            q = q.Where(r => fg.Length > 0 && BareProc(ProcNameOf(r)).Equals(fg, StringComparison.OrdinalIgnoreCase));

        var rows = SortConnections(q.ToList(), fg, fgTop);

        // 表头排序箭头
        for (int i = 0; i < ConnColNames.Length && i < _lstConnections.Columns.Count; i++)
            _lstConnections.Columns[i].Text = ConnColNames[i] + (i == _connSortColumn ? (_connSortAscending ? " ↑" : " ↓") : "");

        // 当前列表项与目标顺序逐项比对
        int curCount = _lstConnections.Items.Count;
        bool sameOrder = rows.Count == curCount;
        if (sameOrder)
        {
            for (int i = 0; i < rows.Count; i++)
            {
                if ((_lstConnections.Items[i].Tag as string) != rows[i].Id)
                {
                    sameOrder = false;
                    break;
                }
            }
        }

        if (sameOrder)
        {
            // 顺序完全一致：只原地刷新文本/颜色/提示，不 Clear、不重建 → 滚动位置/选中/焦点完全不动
            _lstConnections.BeginUpdate();
            try
            {
                for (int i = 0; i < rows.Count; i++)
                    UpdateConnectionRow(_lstConnections.Items[i], rows[i]);
            }
            finally { _lstConnections.EndUpdate(); }
        }
        else if (rows.Count > curCount && IsItemPrefix(rows))
        {
            // 原有行完全保留、只在末尾新增（新连接多的时候常见）：追加即可，不打断滚动
            _lstConnections.BeginUpdate();
            try
            {
                for (int i = 0; i < curCount; i++)
                    UpdateConnectionRow(_lstConnections.Items[i], rows[i]);
                for (int i = curCount; i < rows.Count; i++)
                    _lstConnections.Items.Add(CreateConnectionRow(rows[i]));
            }
            finally { _lstConnections.EndUpdate(); }
        }
        else
        {
            // 集合/顺序变了（新增插在中间、断开或筛选/排序变化）：重建列表，
            // 定时刷新时按“原来最顶部的连接 Id”恢复滚动位置，避免强制跳回顶部/跳到别的行。
            var topId = _lstConnections.TopItem?.Tag as string;
            int oldTopIndex = _lstConnections.TopItem?.Index ?? 0;
            var selectedIds = _lstConnections.SelectedItems.Cast<ListViewItem>()
                .Select(i => i.Tag as string).Where(s => s != null).Cast<string>().ToList();
            bool hadFocus = _lstConnections.Focused;

            _lstConnections.BeginUpdate();
            try
            {
                _lstConnections.Items.Clear();
                foreach (var r in rows)
                {
                    var lvi = CreateConnectionRow(r);
                    if (selectedIds.Contains(r.Id)) lvi.Selected = true;
                    _lstConnections.Items.Add(lvi);
                }
            }
            finally { _lstConnections.EndUpdate(); }

            if (preserveScroll && _lstConnections.Items.Count > 0)
            {
                ListViewItem? restoreTop = null;
                if (!string.IsNullOrEmpty(topId))
                {
                    foreach (ListViewItem it in _lstConnections.Items)
                    {
                        if ((it.Tag as string) == topId) { restoreTop = it; break; }
                    }
                }
                if (restoreTop == null && oldTopIndex > 0)
                    restoreTop = _lstConnections.Items[Math.Min(oldTopIndex, _lstConnections.Items.Count - 1)];
                if (restoreTop != null)
                {
                    try { _lstConnections.TopItem = restoreTop; } catch { }
                }
            }
            if (hadFocus)
            {
                try { _lstConnections.Focus(); } catch { }
            }
        }

        // 状态信息
        int activeCount = all.Count(r => r.IsActive);
        int inactiveCount = all.Count - activeCount;
        bool running = _mihomo?.IsRunning == true;
        string info = running
            ? $"监控中：活动 {activeCount} · 历史 {inactiveCount}"
            : (all.Count > 0 ? $"未加速：仅显示历史（{all.Count} 条）" : "未加速：暂无连接记录");
        if (running && !string.IsNullOrEmpty(_connMonitor?.LastError)) info += " · 读取失败";
        _lblConnInfo.Text = info;
    }

    /// <summary>当前列表项是否正好是目标顺序的前缀</summary>
    private bool IsItemPrefix(List<ConnectionRecord> rows)
    {
        var count = Math.Min(_lstConnections.Items.Count, rows.Count);
        for (int i = 0; i < count; i++)
            if ((_lstConnections.Items[i].Tag as string) != rows[i].Id) return false;
        return true;
    }

    /// <summary>创建一行连接记录（8 列）</summary>
    private static ListViewItem CreateConnectionRow(ConnectionRecord r)
    {
        var lvi = new ListViewItem(ProcNameOf(r)) { Tag = r.Id };
        for (int i = 1; i < ConnColNames.Length; i++) lvi.SubItems.Add("");
        UpdateConnectionRow(lvi, r);
        return lvi;
    }

    /// <summary>原地更新一行连接记录的显示内容（不改变列表顺序与滚动）</summary>
    private static void UpdateConnectionRow(ListViewItem lvi, ConnectionRecord r)
    {
        var proc = ProcNameOf(r);
        string exitText = r.IsRejected
            ? "拦截"
            : (r.IsProxy ? (string.IsNullOrEmpty(r.Exit) ? "代理" : r.Exit) : "直连");
        lvi.Text = proc;
        lvi.SubItems[1].Text = r.Target;
        lvi.SubItems[2].Text = r.Network.Length == 0 ? "-" : r.Network.ToUpperInvariant();
        lvi.SubItems[3].Text = exitText;
        lvi.SubItems[4].Text = r.RuleText;
        lvi.SubItems[5].Text = $"{AccelRecord.FormatBytesShort(r.Upload)}/{AccelRecord.FormatBytesShort(r.Download)}";
        lvi.SubItems[6].Text = r.StartTime == default ? "-" : r.StartTime.ToString("HH:mm:ss");
        lvi.SubItems[7].Text = r.IsActive ? "活动中" : "已断开";

        var tip = new System.Text.StringBuilder();
        if (r.ProcessPath.Length > 0) tip.AppendLine("路径: " + r.ProcessPath);
        tip.AppendLine("目标: " + r.Target +
            (r.DestinationIp.Length > 0 && r.Host.Length > 0 ? $" ({r.DestinationIp})" : ""));
        if (r.Chains.Length > 0) tip.AppendLine("链路: " + r.Chains);
        if (r.RuleText.Length > 0) tip.AppendLine("规则: " + r.RuleText);
        tip.AppendLine($"开始: {r.StartTime:yyyy-MM-dd HH:mm:ss}" +
            (r.EndTime.HasValue ? $"\n结束: {r.EndTime:yyyy-MM-dd HH:mm:ss}" : ""));
        tip.AppendLine($"流量: ↑{AccelRecord.FormatBytes(r.Upload)}  ↓{AccelRecord.FormatBytes(r.Download)}");
        lvi.ToolTipText = tip.ToString().TrimEnd();

        if (!r.IsActive) lvi.ForeColor = Color.FromArgb(130, 130, 130);
        else if (r.IsRejected) lvi.ForeColor = Color.FromArgb(190, 40, 40);
        else if (r.IsProxy) lvi.ForeColor = Color.FromArgb(0, 115, 0);
        else lvi.ForeColor = SystemColors.WindowText;
    }

    /// <summary>连接页排序：按列排序，可选前台程序置顶；默认活动在前</summary>
    private List<ConnectionRecord> SortConnections(List<ConnectionRecord> rows, string fgProc, bool fgTop)
    {
        IOrderedEnumerable<ConnectionRecord> ordered;
        if (_connSortColumn < 0)
        {
            ordered = rows.OrderByDescending(r => r.IsActive).ThenByDescending(r => r.LastSeen);
        }
        else
        {
            Func<ConnectionRecord, object> key = _connSortColumn switch
            {
                0 => r => ProcNameOf(r),
                1 => r => r.Target,
                2 => r => r.Network,
                3 => r => r.IsRejected ? 2 : (r.IsProxy ? 0 : 1),
                4 => r => r.RuleText,
                5 => r => r.Upload + r.Download,
                6 => r => r.StartTime,
                7 => r => r.IsActive ? 0 : 1,
                _ => r => r.Target
            };
            ordered = _connSortAscending ? rows.OrderBy(key) : rows.OrderByDescending(key);
        }
        var list = ordered.ToList();
        if (fgTop && fgProc.Length > 0)
        {
            list = list.OrderByDescending(r =>
                BareProc(ProcNameOf(r)).Equals(fgProc, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        return list;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // 关闭流程要能容忍任何一步失败：之前整段套一个 try/catch，
        // 只要 RecordSession/SaveConfig 里抛一次异常，后面的 _mihomo.Stop()
        // 就永远不会执行 → 内核留在后台（任务管理器里能看到 mihomo.exe 还在跑）。
        // 现在每一步单独保护，任何一步失败都不影响后面的清理。
        if (!_closing)
        {
            _closing = true;

            // 0) 第一时间通知探测模块进入关闭状态：
            //    否则"测速线程刚好在启动内核"和"关闭清理"会赛跑，
            //    结果是程序退出了但临时内核还在后台跑
            NodeProbe.BeginShutdown();

            // 1) 先停流量监控和测速任务，避免它们在关闭过程中回调 UI
            TryStep("停止流量监控", () => StopTrafficMonitor());
            TryStep("停止流量统计定时器", () => _trafficClearTimer?.Stop());
            TryStep("停止测速", () =>
            {
                try { _testCts?.Cancel(); } catch { }
            });
            TryStep("停止转圈动画", () => _spinTimer?.Stop());

            // 连接监控：停定时器并保存历史（即使断开也可回看）
            TryStep("停止连接监控", () => _connTimer?.Stop());
            TryStep("保存连接历史", () => _connMonitor?.SaveHistory(force: true));

            // 2) 记录本次加速（纯统计，失败无所谓）
            TryStep("记录加速会话", () =>
            {
                if (_mihomo != null) RecordSession(_sessionNode);
            });

            // 3) 内核：这是最重要的一步，必须尽力执行
            TryStep("停止内核", () => _mihomo?.Stop());
            TryStep("清理临时内核", () => NodeProbe.KillAllTempKernels());

            // 4) 保存配置（失败也不该阻止退出）
            TryStep("保存配置", SaveConfig);
        }

        base.OnFormClosing(e);
    }

    /// <summary>执行一步清理动作，异常只记日志不中断后续步骤</summary>
    private static void TryStep(string what, Action action)
    {
        try { action(); }
        catch (Exception ex)
        {
            try { System.Diagnostics.Debug.WriteLine($"[关闭] {what} 失败: {ex.Message}"); } catch { }
        }
    }
}

/// <summary>简单输入框</summary>
public static class Prompt
{
    public static string? ShowDialog(string text, string title, string? initial = null)
    {
        using var form = new Form { Text = title, Size = new Size(560, 240), StartPosition = FormStartPosition.CenterParent, FormBorderStyle = FormBorderStyle.FixedDialog, MinimizeBox = false, MaximizeBox = false };
        var tb = new TextBox { Multiline = true, Dock = DockStyle.Fill, Font = new Font("Consolas", 10), ScrollBars = ScrollBars.Vertical, Text = initial ?? "" };
        var ok = new Button { Text = "确定", DialogResult = DialogResult.OK, Dock = DockStyle.Bottom };
        var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, Dock = DockStyle.Bottom };
        form.Controls.Add(tb); form.Controls.Add(ok); form.Controls.Add(cancel);
        form.AcceptButton = ok; form.CancelButton = cancel;
        return form.ShowDialog() == DialogResult.OK ? tb.Text : null;
    }
}
