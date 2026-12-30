using System.Net;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace VoxaSquad.Client;

public sealed class MainForm : Form
{
    private Settings _settings = new();
    private string _token = "";
    private string _role = "";
    private int _currentChannelId = 0;
    private string _currentChannelName = "";
    private bool _voiceJoined = false;

    private readonly WsClient _ws = new();
    private volatile AudioPipeline? _audio;

    private readonly List<ServerApi.Channel> _channels = new();
    private bool _wsEventsWired = false;
    private bool _autoReconnect = false;
    private int _reconnectAttempts = 0;

    // UI
    private ComboBox cboServer = null!;
    private Label lblHeaderStatus = null!;
    private Label lblIdentityCompact = null!;
    private Button btnLogoutCompact = null!;
    private Button btnTopToggle = null!;
    private TableLayoutPanel _headerPanel = null!;
    private Panel _authPanel = null!;
    private bool _topBlockVisible = true;
    private TextBox txtUsername = null!;
    private TextBox txtPassword = null!;
    private Button btnLogin = null!;
    private Button btnRegister = null!;
    private Button btnLogout = null!;
    private Button btnMicMute = null!;
    private Button btnSpkMute = null!;
    private Button btnNoiseMute = null!;
    private ComboBox cboMicDevice = null!;
    private ComboBox cboSpkDevice = null!;
    private ComboBox cboPreset = null!;
    private readonly ToolTip toolTipMic = new();
    private readonly ToolTip toolTipSpk = new();
    private readonly ToolTip toolTipNoise = new();

    // Глобальные хоткеи (работают, когда окно не в фокусе):
    // Ctrl+Alt+V — голос вкл/выкл, M — микрофон, S — динамик, N — шумодав.
    private const int HK_VOICE = 0xA1, HK_MIC = 0xA2, HK_SPK = 0xA3, HK_NOISE = 0xA4;
    private bool _hotkeysRegistered = false;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    private const uint MOD_ALT = 0x0001, MOD_CONTROL = 0x0002;
    private const int WM_HOTKEY = 0x0312;
    private bool _autoConnectStarted = false;
    private bool _authBusy = false;
    private bool _suppressJoin = false;
    private TableLayoutPanel _rootLayout = null!;
    private SplitContainer _splitOuter = null!;
    private SplitContainer _splitInner = null!;
    private ListBox lstUsers = null!;
    private Button btnCreateChannel = null!;
    private readonly Dictionary<int, List<(string Username, string Role, int Protected)>> _channelUsers = new();
    private List<(string Username, string Role, int Protected, int ChannelId)>? _allOnline;
    private Label lblIdentity = null!;
    private ListBox lstChannels = null!;
    private Label lblChannelTitle = null!;
    private RichTextBox rtbChat = null!;
    private TextBox txtMsg = null!;
    private Button btnSend = null!;
    private Button btnVoice = null!;
    private Label lblVoiceState = null!;
    private ProgressBar pbrMic = null!;
    private DateTime _lastLevelUi = DateTime.MinValue;
    private bool _actorProtected = false;   // actor is the owner (protected root Admin)
    private int _ctxChannelId = 0;          // channel under right-click context menu
    private readonly List<(string Username, string Role, int Protected)> _userEntries = new();
    // Индексы строк-заголовков групп в lstUsers (не кликабельны для контекстного меню)
    private readonly HashSet<int> _userGroupRows = new();
    private Label lblStatusBar = null!;

    public MainForm()
    {
        BuildUi();
        LoadSettings();
        RestoreGeometry();
        LoadWindowIcon();
    }

    /// <summary>Иконка окна из embedded-ресурса: WinForms по умолчанию НЕ берёт иконку exe
    /// для title-bar/taskbar — задаём явно.</summary>
    private void LoadWindowIcon()
    {
        try
        {
            using var res = typeof(MainForm).Assembly.GetManifestResourceStream("voxa-app.ico");
            if (res != null) Icon = new Icon(res);
        }
        catch { }
    }

    private void BuildUi()
    {
        Text = "VoxaSquad";
        Width = 920;
        Height = 720;
        StartPosition = FormStartPosition.CenterScreen;
        Font = new Font("Segoe UI", 9.5f);
        BackColor = Color.FromArgb(24, 26, 29); // единая тёмная тема

        // Root layout: единый TableLayoutPanel вместо Dock-стеков формы —
        // детерминированные ячейки, никаких перекрытий (Dock-стек ломал main).
        _rootLayout = new TableLayoutPanel {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4,
            Margin = new Padding(0), Padding = new Padding(0),
        };
        _rootLayout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        _rootLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 40f));   // header
        _rootLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 52f));   // auth
        _rootLayout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));   // list | main | users
        _rootLayout.RowStyles.Add(new RowStyle(SizeType.Absolute, 30f));   // status

        // header (TableLayoutPanel — стабильная раскладка, без наездов Dock-стека)
        var header = new TableLayoutPanel {
            Dock = DockStyle.Top, Height = 40, BackColor = Color.FromArgb(33, 37, 41),
            ColumnCount = 3, RowCount = 1, Margin = new Padding(0), Padding = new Padding(0),
        };
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        var headerServerLabel = new Label { Text = "Сервер:", ForeColor = Color.Gainsboro, AutoSize = true, Margin = new Padding(8, 12, 4, 0), Font = new Font("Segoe UI", 9f) };
        // Комбобокс истории серверов: можно выбрать готовый или ввести новый (DropDown).
        cboServer = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDown, Margin = new Padding(0, 6, 6, 6), BackColor = Color.FromArgb(45, 49, 54), ForeColor = Color.FromArgb(230, 230, 230), FlatStyle = FlatStyle.Flat };
        // Enter сохраняет выбранный/введённый адрес — удобно при переезде сервера
        cboServer.KeyDown += (_, e) =>
        {
            if (e.KeyCode != Keys.Enter) return;
            SaveServerAddress(cboServer.Text.Trim());
        };
        lblHeaderStatus = new Label { AutoSize = true, ForeColor = Color.Gainsboro, Margin = new Padding(0, 12, 10, 0), TextAlign = ContentAlignment.MiddleLeft };
        lblHeaderStatus.Text = "Не подключено";
        header.Controls.Add(headerServerLabel, 0, 0);
        header.Controls.Add(cboServer, 1, 0);
        header.Controls.Add(lblHeaderStatus, 2, 0);
        _headerPanel = header;
        _rootLayout.Controls.Add(header, 0, 0);

        // auth panel
        var authPanel = new Panel { Dock = DockStyle.Top, Height = 52, BackColor = Color.FromArgb(33, 37, 41) };
        txtUsername = new TextBox { PlaceholderText = "username", Dock = DockStyle.Left, Width = 140, Margin = new Padding(8, 12, 4, 8), BackColor = Color.FromArgb(45, 49, 54), ForeColor = Color.FromArgb(230, 230, 230) };
        txtPassword = new TextBox { PlaceholderText = "password (8+)", UseSystemPasswordChar = true, Dock = DockStyle.Left, Width = 140, Margin = new Padding(4, 12, 4, 8), BackColor = Color.FromArgb(45, 49, 54), ForeColor = Color.FromArgb(230, 230, 230) };
        btnLogin = new Button { Text = "Войти", Dock = DockStyle.Left, Width = 90, Margin = new Padding(4, 12, 4, 8), BackColor = Color.FromArgb(23, 162, 184), ForeColor = Color.White, FlatStyle = FlatStyle.Flat };
        btnRegister = new Button { Text = "Регистрация", Dock = DockStyle.Left, Width = 100, Margin = new Padding(4, 12, 4, 8), FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(45, 49, 54), ForeColor = Color.FromArgb(230, 230, 230) };
        btnLogin.Click += async (_, _) => await DoLogin(false);
        btnRegister.Click += async (_, _) => await DoLogin(true);
        btnLogout = new Button { Text = "Выйти", Dock = DockStyle.Left, Width = 90, Margin = new Padding(4, 12, 4, 8), FlatStyle = FlatStyle.Flat, Visible = false, BackColor = Color.FromArgb(45, 49, 54), ForeColor = Color.FromArgb(230, 230, 230) };
        btnLogout.Click += (_, _) => DoLogout();
        // Компактный «Выйти» в статусбаре — виден только при активной сессии,
        // когда верхний блок (шапка+вход) скрыт.
        btnLogoutCompact = new Button { Text = "Выйти", AutoSize = true, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(45, 49, 54), ForeColor = Color.FromArgb(230, 230, 230), Margin = new Padding(6, 1, 8, 1), Visible = false };
        btnLogoutCompact.Click += (_, _) => DoLogout();
        lblIdentity = new Label { Text = "", Dock = DockStyle.Right, AutoSize = true, Anchor = AnchorStyles.Right, Padding = new Padding(0, 15, 8, 0), Font = new Font("Segoe UI", 9f, FontStyle.Bold), ForeColor = Color.FromArgb(200, 200, 200) };
        authPanel.Controls.Add(lblIdentity);
        authPanel.Controls.Add(btnLogout);
        authPanel.Controls.Add(btnRegister);
        authPanel.Controls.Add(btnLogin);
        authPanel.Controls.Add(txtPassword);
        authPanel.Controls.Add(txtUsername);
        _authPanel = authPanel;
        _rootLayout.Controls.Add(authPanel, 0, 1);

        // channels (left) + create button under the list
        lstChannels = new ListBox { Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle, BackColor = Color.FromArgb(24, 26, 29), ForeColor = Color.FromArgb(230, 230, 230) };
        lstChannels.SelectedIndexChanged += async (_, _) => await OnChannelSelected();
        lstChannels.MouseUp += OnChannelMouseUp;

        var leftCol = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 2, Margin = new Padding(0), Padding = new Padding(0) };
        leftCol.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        leftCol.RowStyles.Add(new RowStyle(SizeType.Absolute, 36f));
        btnCreateChannel = new Button { Dock = DockStyle.Fill, Text = "＋ Создать канал", BackColor = Color.FromArgb(45, 49, 54), ForeColor = Color.FromArgb(230, 230, 230), FlatStyle = FlatStyle.Flat, Visible = false };
        btnCreateChannel.Click += async (_, _) => await CreateChannelViaButton();
        leftCol.Controls.Add(lstChannels, 0, 0);
        leftCol.Controls.Add(btnCreateChannel, 0, 1);

        // status bar (bottom-most): текст слева, при сессии — имя и «Выйти» справа
        var statusBar = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1, Margin = new Padding(0), Padding = new Padding(0), BackColor = Color.FromArgb(33, 37, 41) };
        statusBar.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        statusBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        statusBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        statusBar.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        lblStatusBar = new Label { Dock = DockStyle.Fill, Text = "VoxaSquad", ForeColor = Color.FromArgb(200, 200, 200), Font = new Font("Segoe UI", 8f), Padding = new Padding(8, 8, 0, 0), TextAlign = ContentAlignment.MiddleLeft };
        lblIdentityCompact = new Label { AutoSize = true, ForeColor = Color.FromArgb(230, 230, 230), Font = new Font("Segoe UI", 9f, FontStyle.Bold), TextAlign = ContentAlignment.MiddleLeft, Margin = new Padding(0, 8, 6, 0), Visible = false };
        // «Сервер ▾» — вернуть верхний блок (смена сервера/выход), когда он скрыт.
        // Фиксированная высота 20px + Anchor справа — кнопки не вылезают за 24px статусбара.
        var compactBtnFont = new Font("Segoe UI", 7.5f);
        btnTopToggle = new Button { Text = "Сервер ▾", AutoSize = false, Height = 22, Width = 74, Font = compactBtnFont, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(45, 49, 54), ForeColor = Color.FromArgb(230, 230, 230), Margin = new Padding(0, 3, 4, 3), Anchor = AnchorStyles.Right, Visible = false };
        btnTopToggle.Click += (_, _) => SetTopBlockVisible(!_topBlockVisible);
        btnLogoutCompact = new Button { Text = "Выйти", AutoSize = false, Height = 22, Width = 56, Font = compactBtnFont, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(45, 49, 54), ForeColor = Color.FromArgb(230, 230, 230), Margin = new Padding(0, 3, 8, 3), Anchor = AnchorStyles.Right, Visible = false };
        btnLogoutCompact.Click += (_, _) => DoLogout();
        statusBar.Controls.Add(lblStatusBar, 0, 0);
        statusBar.Controls.Add(lblIdentityCompact, 1, 0);
        statusBar.Controls.Add(btnTopToggle, 2, 0);
        statusBar.Controls.Add(btnLogoutCompact, 3, 0);
        _rootLayout.Controls.Add(statusBar, 0, 3);

        // main content area (right/center) — TableLayoutPanel: строки [заголовок | чат | низ]
        var main = new TableLayoutPanel {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3,
            Margin = new Padding(0), Padding = new Padding(0),
        };
        main.RowStyles.Add(new RowStyle(SizeType.Absolute, 30f));
        main.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
        main.RowStyles.Add(new RowStyle(SizeType.Absolute, 176f));

        // channel title bar (видимый индикатор текущего канала)
        lblChannelTitle = new Label {
            Dock = DockStyle.Fill, Text = "Канал: —", TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = Color.FromArgb(230, 230, 230), BackColor = Color.FromArgb(45, 49, 54),
            Font = new Font("Segoe UI", 10f, FontStyle.Bold), Padding = new Padding(10, 0, 0, 0),
        };

        // chat window
        rtbChat = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true, Font = new Font("Consolas", 11f), BorderStyle = BorderStyle.None, BackColor = Color.FromArgb(24, 26, 29), ForeColor = Color.FromArgb(230, 230, 230), WordWrap = true };

        // bottom controls — TLP: строки [отправка | голос | кнопки-тумблеры | устройства]
        var bottom = new TableLayoutPanel {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4,
            Margin = new Padding(0), Padding = new Padding(0, 8, 0, 0), BackColor = Color.FromArgb(33, 37, 41),
        };
        bottom.RowStyles.Add(new RowStyle(SizeType.Absolute, 44f));
        bottom.RowStyles.Add(new RowStyle(SizeType.Absolute, 46f));
        bottom.RowStyles.Add(new RowStyle(SizeType.Absolute, 42f));
        bottom.RowStyles.Add(new RowStyle(SizeType.Absolute, 38f));

        var sendRow = new TableLayoutPanel {
            Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1,
            Margin = new Padding(0), Padding = new Padding(8, 4, 8, 4), BackColor = Color.FromArgb(33, 37, 41),
        };
        sendRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        sendRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 106f));
        txtMsg = new TextBox { Dock = DockStyle.Fill, PlaceholderText = "Сообщение в канале...", Font = new Font("Segoe UI", 11f), BorderStyle = BorderStyle.FixedSingle };
        btnSend = new Button { Dock = DockStyle.Fill, Text = "Отправить", BackColor = Color.FromArgb(23, 162, 184), ForeColor = Color.White, FlatStyle = FlatStyle.Flat, Margin = new Padding(6, 0, 0, 0) };
        btnSend.Click += async (_, _) => await SendMessage();
        txtMsg.KeyPress += async (_, e) => { if (e.KeyChar == (char)Keys.Enter) { e.Handled = true; await SendMessage(); } };
        sendRow.Controls.Add(txtMsg, 0, 0);
        sendRow.Controls.Add(btnSend, 1, 0);

        var voiceRow = new TableLayoutPanel {
            Dock = DockStyle.Fill, ColumnCount = 3, RowCount = 1,
            Margin = new Padding(0), Padding = new Padding(8, 6, 8, 6), BackColor = Color.FromArgb(33, 37, 41),
        };
        voiceRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 228f));
        voiceRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        voiceRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 158f));
        btnVoice = new Button { Dock = DockStyle.Fill, Text = "🎤 Присоединиться к голосу", BackColor = Color.FromArgb(40, 167, 69), ForeColor = Color.White, FlatStyle = FlatStyle.Flat };
        btnVoice.Click += (_, _) => ToggleVoice();
        pbrMic = new ProgressBar { Style = ProgressBarStyle.Continuous, Size = new Size(150, 20), Anchor = AnchorStyles.Top | AnchorStyles.Right, Margin = new Padding(8, 6, 0, 0) };
        lblVoiceState = new Label { Dock = DockStyle.Fill, AutoSize = false, ForeColor = Color.FromArgb(200, 200, 200), Text = "Голос: вы не в канале", Font = new Font("Segoe UI", 10f), TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(12, 0, 0, 0) };
        voiceRow.Controls.Add(btnVoice, 0, 0);
        voiceRow.Controls.Add(lblVoiceState, 1, 0);
        voiceRow.Controls.Add(pbrMic, 2, 0);

        // row 3: квадратные кнопки-тумблеры (иконка+цвет = состояние), слева
        var togglesRow = new TableLayoutPanel {
            Dock = DockStyle.Fill, ColumnCount = 4, RowCount = 1,
            Margin = new Padding(0), Padding = new Padding(8, 2, 8, 2), BackColor = Color.FromArgb(33, 37, 41),
        };
        togglesRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 46f));
        togglesRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 46f));
        togglesRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 46f));
        togglesRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        // единый размер и вертикальные отступы у всех трёх кнопок — строка ровная
        // почти квадрат: колонка 48px, маргин 2 → кнопка ~44x40; иконка 12pt влезаает
        var sqMargin = new Padding(2, 2, 2, 2);
        btnMicMute = new Button { Dock = DockStyle.Fill, Text = "🎤", Font = new Font("Segoe UI Emoji", 12f), TextAlign = ContentAlignment.MiddleCenter, Margin = sqMargin, BackColor = Color.FromArgb(120, 120, 120), ForeColor = Color.White, FlatStyle = FlatStyle.Flat, Enabled = false };
        btnMicMute.Click += (_, _) => ToggleMicMute();
        toolTipMic.SetToolTip(btnMicMute, "Микрофон (Ctrl+Alt+M)");
        btnSpkMute = new Button { Dock = DockStyle.Fill, Text = "🔊", Font = new Font("Segoe UI Emoji", 12f), TextAlign = ContentAlignment.MiddleCenter, Margin = sqMargin, BackColor = Color.FromArgb(120, 120, 120), ForeColor = Color.White, FlatStyle = FlatStyle.Flat, Enabled = false };
        btnSpkMute.Click += (_, _) => ToggleSpeakerMute();
        toolTipSpk.SetToolTip(btnSpkMute, "Динамик (Ctrl+Alt+S)");
        // Шумодав — единственная бинарная ручка: дефолты модели RNNoise оптимальны
        btnNoiseMute = new Button { Dock = DockStyle.Fill, Text = "🧹", Font = new Font("Segoe UI Emoji", 12f), TextAlign = ContentAlignment.MiddleCenter, Margin = sqMargin, BackColor = Color.FromArgb(120, 120, 120), ForeColor = Color.White, FlatStyle = FlatStyle.Flat, Enabled = false };
        btnNoiseMute.Click += (_, _) => ToggleNoiseSuppression();
        toolTipNoise.SetToolTip(btnNoiseMute, "Шумодав RNNoise (Ctrl+Alt+N)");
        // пресет микрофона — компактный комбо в пустой колонке-заполнителе (интерфейс не усложняем)
        cboPreset = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(45, 49, 54), ForeColor = Color.FromArgb(230, 230, 230), Width = 150, Anchor = AnchorStyles.Right, Margin = new Padding(0, 4, 8, 4) };
        cboPreset.Items.Add("— цепочка выкл —");
        cboPreset.Items.Add("Динамический");
        cboPreset.Items.Add("Конденсаторный");
        cboPreset.Items.Add("Нейтральный");
        cboPreset.Items.Add("Радио");
        cboPreset.SelectedIndexChanged += (_, _) => OnPresetChanged();
        togglesRow.Controls.Add(btnMicMute, 0, 0);
        togglesRow.Controls.Add(btnSpkMute, 1, 0);
        togglesRow.Controls.Add(btnNoiseMute, 2, 0);
        togglesRow.Controls.Add(cboPreset, 3, 0);

        // row 4: выбор устройств — два комбо с подписями, на своей строке (широкие)
        var devicesRow = new TableLayoutPanel {
            Dock = DockStyle.Fill, ColumnCount = 5, RowCount = 1,
            Margin = new Padding(0), Padding = new Padding(8, 2, 8, 4), BackColor = Color.FromArgb(33, 37, 41),
        };
        // подписи без иконок (иконки уже есть на кнопках-тумблерах); ширина 92px — «Микрофон:» влезает без переноса
        devicesRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 92f));
        devicesRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        devicesRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 82f));
        devicesRow.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        devicesRow.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 8f));
        var lblMicDev = new Label { Dock = DockStyle.Fill, Text = "Микрофон:", ForeColor = Color.FromArgb(200, 200, 200), Font = new Font("Segoe UI", 9f), TextAlign = ContentAlignment.MiddleLeft };
        var lblSpkDev = new Label { Dock = DockStyle.Fill, Text = "Динамик:", ForeColor = Color.FromArgb(200, 200, 200), Font = new Font("Segoe UI", 9f), TextAlign = ContentAlignment.MiddleLeft };
        cboMicDevice = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(45, 49, 54), ForeColor = Color.FromArgb(230, 230, 230), Margin = new Padding(2, 2, 6, 2), DropDownWidth = 320, Enabled = false };
        cboMicDevice.SelectedIndexChanged += (_, _) => OnDeviceComboChanged(mic: true);
        cboSpkDevice = new ComboBox { Dock = DockStyle.Fill, DropDownStyle = ComboBoxStyle.DropDownList, FlatStyle = FlatStyle.Flat, BackColor = Color.FromArgb(45, 49, 54), ForeColor = Color.FromArgb(230, 230, 230), Margin = new Padding(2, 2, 6, 2), DropDownWidth = 320, Enabled = false };
        cboSpkDevice.SelectedIndexChanged += (_, _) => OnDeviceComboChanged(mic: false);
        devicesRow.Controls.Add(lblMicDev, 0, 0);
        devicesRow.Controls.Add(cboMicDevice, 1, 0);
        devicesRow.Controls.Add(lblSpkDev, 2, 0);
        devicesRow.Controls.Add(cboSpkDevice, 3, 0);

        bottom.Controls.Add(sendRow, 0, 0);
        bottom.Controls.Add(voiceRow, 0, 1);
        bottom.Controls.Add(togglesRow, 0, 2);
        bottom.Controls.Add(devicesRow, 0, 3);

        main.Controls.Add(lblChannelTitle, 0, 0);
        main.Controls.Add(rtbChat, 0, 1);
        main.Controls.Add(bottom, 0, 2);

        // participants (right column): channel members; admin sees everyone online
        var usersPanel = new GroupBox { Text = "Участники", Dock = DockStyle.Fill, BackColor = Color.FromArgb(24, 26, 29), ForeColor = Color.FromArgb(230, 230, 230) };
        lstUsers = new ListBox { Dock = DockStyle.Fill, BorderStyle = BorderStyle.FixedSingle, BackColor = Color.FromArgb(24, 26, 29), ForeColor = Color.FromArgb(230, 230, 230) };
        lstUsers.MouseUp += OnUserMouseUp;
        usersPanel.Controls.Add(lstUsers);

        // Динамические колонки: вложенные SplitContainers (каналы | центр | участники),
        // границы тянутся мышью, расстояния сохраняются в settings.json
        _splitOuter = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.None, SplitterWidth = 5, BackColor = Color.FromArgb(33, 37, 41), Margin = new Padding(0) };
        _splitInner = new SplitContainer { Dock = DockStyle.Fill, FixedPanel = FixedPanel.None, SplitterWidth = 5, BackColor = Color.FromArgb(33, 37, 41), Margin = new Padding(0) };
        _splitOuter.Panel1.Controls.Add(leftCol);
        _splitInner.Panel1.Controls.Add(main);
        _splitInner.Panel2.Controls.Add(usersPanel);
        _splitOuter.Panel2.Controls.Add(_splitInner);
        _splitOuter.Panel1.BackColor = Color.FromArgb(24, 26, 29);
        _splitInner.Panel1.BackColor = Color.FromArgb(24, 26, 29);
        _splitInner.Panel2.BackColor = Color.FromArgb(24, 26, 29);
        // min sizes 0 — чтобы двойной клик по границе мог свернуть колонку в ноль
        _splitOuter.Panel1MinSize = 0;
        _splitOuter.Panel2MinSize = 0;
        _splitInner.Panel1MinSize = 0;
        _splitInner.Panel2MinSize = 0;
        _splitOuter.MouseDoubleClick += (_, e) => ToggleSplitCollapse(_splitOuter, _settings.LeftSplit, false, e.Location);
        _splitInner.MouseDoubleClick += (_, e) => ToggleSplitCollapse(_splitInner, _settings.RightSplit, true, e.Location);
        _rootLayout.Controls.Add(_splitOuter, 0, 2);
        Controls.Add(_rootLayout);
    }

    #region session

    private void LoadSettings()
    {
        _settings = Settings.Load();
        PopulateServerCombo();
        PopulateDeviceCombos();
        cboPreset.SelectedIndex = !_settings.VoiceChain ? 0 : _settings.MicPreset switch
        {
            "dynamic" => 1,
            "condenser" => 2,
            "radio" => 4,
            _ => 3,
        };
        txtUsername.Text = _settings.Username;
        SetHeaderStatus("Не подключено");
        // Авто-сессия стартует в OnHandleCreated: в конструкторе ещё нет UI-контекста,
        // и продолжение после await уходило бы в пул потоков (cross-thread падение).
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        RegisterHotkeys();
        if (_autoConnectStarted) return;
        _autoConnectStarted = true;
        if (_settings.RefreshToken != "")
            _ = AutoLogin();              // молчий вход по refresh-токену, без пароля
        else if (_settings.ApiToken != "")
        {
            _token = _settings.ApiToken;  // legacy: токен из старых настроек
            _ = TryAutoConnect();
        }
    }

    /// <summary>Регистрирует глобальные хоткеи на handle формы; при занятой комбинации
    /// (другое приложение) — молча пропускает конкретный хоткей, остальным работает.</summary>
    private void RegisterHotkeys()
    {
        if (_hotkeysRegistered || !IsHandleCreated) return;
        _hotkeysRegistered = true;
        TryRegister(HK_VOICE, (uint)Keys.V);
        TryRegister(HK_MIC, (uint)Keys.M);
        TryRegister(HK_SPK, (uint)Keys.S);
        TryRegister(HK_NOISE, (uint)Keys.N);
    }

    private void TryRegister(int id, uint vk)
    {
        try { RegisterHotKey(Handle, id, MOD_CONTROL | MOD_ALT, vk); }
        catch { }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY)
        {
            int id = m.LParam.ToInt32();
            PostToUi(() => HandleHotkey(id));
            return;
        }
        base.WndProc(ref m);
    }

    private void HandleHotkey(int id)
    {
        switch (id)
        {
            case HK_VOICE: ToggleVoice(); break;
            case HK_MIC:
                if (_audio != null) { ToggleMicMute(); SetStatusBar("Хоткей: микрофон переключён"); }
                break;
            case HK_SPK:
                if (_audio != null) { ToggleSpeakerMute(); SetStatusBar("Хоткей: динамик переключён"); }
                break;
            case HK_NOISE:
                if (_audio != null) { ToggleNoiseSuppression(); SetStatusBar("Хоткей: шумодав переключён"); }
                break;
        }
    }

    private async Task AutoLogin()
    {
        int attempt = 0;
        while (_settings.RefreshToken != "" && _token == "")
        {
            try
            {
                var login = await ServerApi.RefreshAsync(_settings.ServerAddress, _settings.RefreshToken);
                if (_token != "") return; // user logged in manually while the request was in flight
                _settings.ApiToken = login.Token;
                _settings.RefreshToken = login.RefreshToken; // ротация
                _settings.Username = login.Username;
                _settings.Save();
                ApplySession(login.Token, login.Role, login.Protected == 1);
                await ConnectWs();
                return;
            }
            catch (Exception ex) when (IsAuthRejected(ex))
            {
                SessionExpired(ex.Message);
                return;
            }
            catch (Exception ex)
            {
                // Network/server hiccup: keep tokens and retry until the server is back
                // (or the user logs in manually, which sets _token and stops this loop).
                attempt++;
                SetHeaderStatus($"Сервер недоступен — повтор входа ({attempt})...");
                SetStatusBar(ex.Message);
                await Task.Delay(15000);
            }
        }
    }

    /// <summary>Only an explicit 401 from the server means the stored token is dead.</summary>
    private static bool IsAuthRejected(Exception ex) =>
        ex is HttpRequestException { StatusCode: HttpStatusCode.Unauthorized };

    /// <summary>Применяет сессию: роль берётся только с сервера, в настройках её нет.</summary>
    private void ApplySession(string token, string role, bool actorProtected)
    {
        _token = token;
        _role = role;
        _actorProtected = actorProtected;
        SetIdentity($"{_settings.Username} ({role})");
        btnCreateChannel.Visible = role == "admin";
        SetTopBlockVisible(false);
    }

    /// <summary>При активной сессии весь верхний блок скрыт (как у аналогов — ты уже вошёл);
    /// имя и «Выйти» переезжают в компактный статусбар.</summary>
    private void SetAuthVisible(bool visible)
    {
        txtUsername.Visible = visible;
        txtPassword.Visible = visible;
        btnLogin.Visible = visible;
        btnRegister.Visible = visible;
        btnLogout.Visible = !visible;
        SetTopBlockVisible(visible);
    }

    private void DoLogout()
    {
        if (_settings.RefreshToken != "")
            _ = ServerApi.LogoutAsync(_settings.ServerAddress, _settings.RefreshToken); // revoke on server
        _settings.ApiToken = "";
        _settings.RefreshToken = "";
        _settings.Save();
        _channelUsers.Clear();
        _allOnline = null;
        lstUsers.Items.Clear();
        _token = "";
        _role = "";
        _currentChannelId = 0;
        _currentChannelName = "";
        _autoReconnect = false;
        var audio = _audio;
        _audio = null;
        if (audio != null)
        {
            audio.OnLevel -= OnMicLevel;
            try { audio.Dispose(); } catch { }
        }
        _ws.Disconnect(); // токен уже пуст — авто-реконнект не запустится
        SetIdentity("");
        btnCreateChannel.Visible = false;
        lblChannelTitle.Text = "Канал: —";
        rtbChat.Clear();
        pbrMic.Value = 0;
        btnVoice.Text = "🎤 Присоединиться к голосу";
        RefreshMuteButtons();
        lblVoiceState.ForeColor = Color.FromArgb(200, 200, 200);
        lblVoiceState.Text = "Голос: вы не в канале";
        SetAuthVisible(true);
        SetHeaderStatus("Не подключено");
    }

    private async Task TryAutoConnect()
    {
        try
        {
            var user = await ServerApi.GetMeAsync(_settings.ServerAddress, _token);
            _settings.Username = user.Username;
            ApplySession(_token, user.Role, user.Protected == 1);
            await ConnectWs();
        }
        catch (Exception ex) when (IsAuthRejected(ex))
        {
            SessionExpired(ex.Message);
        }
        catch (Exception ex)
        {
            // Legacy token without refresh: retry until the server answers or rejects it.
            string lastError = ex.Message;
            int attempt = 0;
            while (_settings.ApiToken != "" && _token == "")
            {
                attempt++;
                SetHeaderStatus($"Сервер недоступен — повтор подключения ({attempt})...");
                SetStatusBar(lastError);
                await Task.Delay(15000);
                try
                {
                    var user = await ServerApi.GetMeAsync(_settings.ServerAddress, _token);
                    _settings.Username = user.Username;
                    ApplySession(_token, user.Role, user.Protected == 1);
                    await ConnectWs();
                    return;
                }
                catch (Exception ex2) when (IsAuthRejected(ex2))
                {
                    SessionExpired(ex2.Message);
                    return;
                }
                catch (Exception ex2)
                {
                    lastError = ex2.Message;
                }
            }
        }
    }

    /// <summary>Revoked/expired session: drop tokens and return to the login form.</summary>
    private void SessionExpired(string message)
    {
        _token = "";
        _autoReconnect = false;
        _settings.ApiToken = "";
        _settings.RefreshToken = "";
        _settings.Save();
        _ws.Disconnect();
        SetIdentity("");
        btnCreateChannel.Visible = false;
        SetAuthVisible(true);
        SetHeaderStatus("Сессия истекла — войдите");
        SetStatusBar(message);
    }

    private async Task ConnectWs()
    {
        try
        {
            if (!_wsEventsWired)
            {
                _ws.OnMessage += OnMessage;
                _ws.OnBinary += OnBinary;
                _ws.OnClosed += () => PostToUi(OnDisconnected);
                _wsEventsWired = true;
            }
            var ticket = await ServerApi.CreateWsTicketAsync(_settings.ServerAddress, _token);
            var wsUri = ServerApi.WsUri(_settings.ServerAddress, ticket);
            await _ws.ConnectAsync(wsUri.ToString());
            SetHeaderStatus("Подключено");
            if (ServerApi.IsInsecure(_settings.ServerAddress))
                SetStatusBar("⚠ Соединение без шифрования (http://) — пароль и токены передаются открыто");
            await RefreshChannels();
            await EnsureJoined(); // гарантированный вход в канал при подключении
        }
        catch (Exception ex)
        {
            if (IsAuthRejected(ex))
            {
                SessionExpired(ex.Message);
                return;
            }
            SetStatusBar(ex.Message);
            OnDisconnected();
        }
    }

    private void OnDisconnected()
    {
        SetHeaderStatus("Отключено");
        lblChannelTitle.Text = "Канал: —";
        EndVoice();

        if (!_autoReconnect && _token != "")
        {
            _autoReconnect = true;
            _ = AutoReconnectLoop();
        }
    }

    private void PostToUi(Action action)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(action); }
        catch (InvalidOperationException) { } // includes ObjectDisposedException
    }

    private async Task AutoReconnectLoop()
    {
        try
        {
            while (_autoReconnect && !_ws.IsConnected)
            {
                _reconnectAttempts++;
                SetHeaderStatus($"Переподключение ({_reconnectAttempts})...");
                await Task.Delay(3000);
                if (_autoReconnect && !_ws.IsConnected)
                {
                    try { await ConnectWs(); } catch { }
                }
            }
        }
        finally
        {
            _autoReconnect = false;
        }
        if (_ws.IsConnected)
        {
            _reconnectAttempts = 0;
            SetHeaderStatus("Подключено");
        }
    }

    private void SetHeaderStatus(string text)
    {
        lblHeaderStatus.Text = text;
        // Когда верхний блок скрыт (активная сессия), дублируем статус в статусбар,
        // чтобы «Сервер недоступен — повтор подключения» и т.п. оставались видимыми.
        if (!_topBlockVisible) SetStatusBar(text);
    }
    private void SetStatusBar(string text) => lblStatusBar.Text = text;

    /// <summary>Скрывает верхний блок (шапка с сервером + панель входа) при активной
    /// сессии — место занимает только статусбар. «Сервер ▾» в статусбаре возвращает его.</summary>
    private void SetTopBlockVisible(bool visible)
    {
        _topBlockVisible = visible;
        _headerPanel.Visible = visible;
        _authPanel.Visible = visible;
        _rootLayout.RowStyles[0].Height = visible ? 40f : 0f;
        _rootLayout.RowStyles[1].Height = visible ? 52f : 0f;
        bool sessionActive = _token != "";
        lblIdentityCompact.Visible = !visible && sessionActive;
        btnLogoutCompact.Visible = !visible && sessionActive;
        btnTopToggle.Visible = !visible;
    }

    /// <summary>Имя+роль видны и в скрытом верхнем блоке (компактно в статусбаре),
    /// и в видимом auth-панели.</summary>
    private void SetIdentity(string text)
    {
        lblIdentity.Text = text;
        lblIdentityCompact.Text = text;
    }

    /// <summary>Сохраняет адрес сервера и ставит его первым в историю (кап 10).
    /// Вызывается при входе, по Enter в комбобоксе и при авто-подключении.</summary>
    private void SaveServerAddress(string address)
    {
        if (string.IsNullOrWhiteSpace(address)) return;
        _settings.ServerAddress = address;
        var hist = _settings.ServerHistory;
        hist.RemoveAll(a => string.Equals(a, address, StringComparison.OrdinalIgnoreCase));
        hist.Insert(0, address);
        while (hist.Count > 10) hist.RemoveAt(hist.Count - 1);
        _settings.Save();
    }

    /// <summary>Заполняет комбобокс историей серверов; текущий адрес — первым.
    /// Пустая история → дефолтный адрес из Settings.</summary>
    private void PopulateServerCombo()
    {
        cboServer.Items.Clear();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(_settings.ServerAddress) && seen.Add(_settings.ServerAddress))
            cboServer.Items.Add(_settings.ServerAddress);
        foreach (var a in _settings.ServerHistory)
            if (!string.IsNullOrWhiteSpace(a) && seen.Add(a.Trim()))
                cboServer.Items.Add(a.Trim());
        cboServer.Text = _settings.ServerAddress;
    }

    #endregion

    #region messages

    // Called on the WS receive thread: all shared state is touched on the UI thread only.
    private void OnMessage(JsonElement msg) => PostToUi(() => HandleMessage(msg));

    private void HandleMessage(JsonElement msg)
    {
        if (!msg.TryGetProperty("type", out var typeEl)) return;
        switch (typeEl.GetString())
        {
            case "welcome":
                if (msg.TryGetProperty("user", out var u))
                {
                    _role = u.TryGetProperty("role", out var roleEl) ? roleEl.GetString() ?? "" : "";
                    _actorProtected = u.TryGetProperty("protected", out var pr) && pr.ValueKind == JsonValueKind.Number && pr.GetInt32() == 1;
                    var uname = u.TryGetProperty("username", out var unEl) ? unEl.GetString() ?? "" : "";
                    SetIdentity($"{uname} ({_role})");
                    btnCreateChannel.Visible = _role == "admin";
                    if (_role == "guest" && _voiceJoined) EndVoice("Голос доступен только участникам (member) и админам");
                }
                if (msg.TryGetProperty("channels", out var chans))
                {
                    _channels.Clear();
                    foreach (var c in chans.EnumerateArray())
                        _channels.Add(new ServerApi.Channel(c.GetProperty("id").GetInt32(), c.GetProperty("name").GetString() ?? ""));
                    RenderChannelList();
                    _ = EnsureJoined();
                }
                break;
            case "joined":
                if (msg.TryGetProperty("name", out var chName)) _currentChannelName = chName.GetString() ?? "";
                lblChannelTitle.Text = $"Канал: {_currentChannelName}";
                if (msg.TryGetProperty("users", out var jusers) && msg.TryGetProperty("channel_id", out var jcid))
                    _channelUsers[jcid.GetInt32()] = ParseUsers(jusers);
                RenderUsers();
                if (msg.TryGetProperty("history", out var history))
                {
                    rtbChat.Clear();
                    int count = 0;
                    foreach (var m in history.EnumerateArray()) { AppendChatLine(m); count++; }
                    if (count == 0)
                        AppendSystemLine($"— Вы в канале «{_currentChannelName}». История пуста — напишите сообщение. —");
                }
                break;
            case "channel_renamed":
            {
                var id = msg.GetProperty("channel_id").GetInt32();
                var name = msg.TryGetProperty("name", out var nm) ? nm.GetString() ?? "" : "";
                for (int i = 0; i < _channels.Count; i++)
                    if (_channels[i].Id == id) _channels[i] = _channels[i] with { Name = name };
                if (_currentChannelId == id)
                {
                    _currentChannelName = name;
                    lblChannelTitle.Text = $"Канал: {name}";
                }
                RenderChannelList();
                break;
            }
            case "presence":
                if (msg.TryGetProperty("channel_id", out var pid) && msg.TryGetProperty("users", out var pusers))
                {
                    _channelUsers[pid.GetInt32()] = ParseUsers(pusers);
                    RenderUsers();
                }
                break;
            case "presence_all":
                if (msg.TryGetProperty("users", out var ausers))
                {
                    _allOnline = ParseAll(ausers);
                    RenderUsers();
                }
                break;
            case "channel_created":
                if (msg.TryGetProperty("channel", out var chEl))
                {
                    var cid = chEl.GetProperty("id").GetInt32();
                    var cname = chEl.GetProperty("name").GetString() ?? "";
                    if (!_channels.Any(c => c.Id == cid))
                        _channels.Add(new ServerApi.Channel(cid, cname));
                    RenderChannelList();
                }
                break;
            case "channel_deleted":
            {
                int did = msg.GetProperty("channel_id").GetInt32();
                _channels.RemoveAll(c => c.Id == did);
                _channelUsers.Remove(did);
                if (_currentChannelId == did)
                {
                    _currentChannelId = 0;
                    rtbChat.Clear();
                }
                RenderChannelList();
                _ = EnsureJoined();
                break;
            }
            case "chat":
                AppendChatLine(msg);
                break;
            case "role":
                if (msg.TryGetProperty("user", out var ru))
                {
                    _role = ru.TryGetProperty("role", out var rr) ? rr.GetString() ?? "" : "";
                    _actorProtected = ru.TryGetProperty("protected", out var rp) && rp.ValueKind == JsonValueKind.Number && rp.GetInt32() == 1;
                    var rname = ru.TryGetProperty("username", out var rn) ? rn.GetString() ?? "" : _settings.Username;
                    SetIdentity($"{rname} ({_role})");
                    btnCreateChannel.Visible = _role == "admin";
                    if (_role == "guest" && _voiceJoined) EndVoice("Голос доступен только участникам (member) и админам");
                    RenderUsers();
                }
                break;
            case "error":
                var err = msg.TryGetProperty("error", out var e) ? e.GetString() : "";
                SetStatusBar($"Ошибка: {err}");
                break;
        }
    }

    // Called on the WS receive thread: decode/playback stays off the UI thread.
    private void OnBinary(byte[] payload) => _audio?.OnInboundFrame(payload);

    /// <summary>Сервисная строка (приглушённый цвет) — подтверждения действий, не история чата.</summary>
    private void AppendSystemLine(string text)
    {
        rtbChat.SelectionStart = rtbChat.TextLength;
        rtbChat.SelectionLength = 0;
        rtbChat.SelectionColor = Color.FromArgb(120, 128, 135);
        rtbChat.AppendText(text + "\r\n");
        rtbChat.SelectionColor = rtbChat.ForeColor;
        rtbChat.ScrollToCaret();
    }

    private void AppendChatLine(JsonElement msg)
    {
        var username = msg.TryGetProperty("username", out var u) ? u.GetString() : "?";
        var text = msg.GetProperty("text").GetString() ?? "";
        string ts = "";
        if (msg.TryGetProperty("created_at", out var t) && t.ValueKind == JsonValueKind.Number)
        {
            try { ts = (DateTimeOffset.FromUnixTimeSeconds((long)t.GetDouble())).LocalDateTime.ToString("HH:mm:ss"); } catch { }
        }
        var line = $"[{ts}] {username}: {text}";
        rtbChat.AppendText(line + "\r\n");
        rtbChat.ScrollToCaret();
    }

    #endregion

    #region actions

    private async Task RefreshChannels()
    {
        try
        {
            var channels = await ServerApi.GetChannelsAsync(_settings.ServerAddress, _token);
            _channels.Clear();
            _channels.AddRange(channels);
            RenderChannelList();
        }
        catch { }
    }

    private void RenderChannelList()
    {
        var keepId = _currentChannelId;
        lstChannels.Items.Clear();
        foreach (var c in _channels)
            lstChannels.Items.Add(new ChannelItem(c.Id, c.Name));

        // сохраняем выбор по id (иначе после переименования клиент прыгает на канал №1)
        int target = -1;
        for (int i = 0; i < lstChannels.Items.Count; i++)
            if (((ChannelItem)lstChannels.Items[i]).Id == keepId) { target = i; break; }

        _suppressJoin = true; // программный выбор не триггерит join — им управляет EnsureJoined/клик
        try
        {
            if (target >= 0) lstChannels.SelectedIndex = target;
            else if (lstChannels.Items.Count > 0) lstChannels.SelectedIndex = 0;
        }
        finally
        {
            _suppressJoin = false;
        }
    }

    /// <summary>Гарантированный вход в текущий/первый канал при подключении —
    /// не зависит от события выбора в списке.</summary>
    private async Task EnsureJoined()
    {
        if (!_ws.IsConnected) return;
        if (_currentChannelId == 0 && _channels.Count > 0) _currentChannelId = _channels[0].Id;
        if (_currentChannelId == 0) return;
        try
        {
            await _ws.SendJsonAsync(new { type = "join", channel_id = _currentChannelId });
        }
        catch (Exception ex)
        {
            SetStatusBar($"Нет соединения с сервером: {ex.Message}");
        }
    }

    private async Task OnChannelSelected()
    {
        if (_suppressJoin) return;
        if (lstChannels.SelectedItem is not ChannelItem item) return;
        _currentChannelId = item.Id;
        _currentChannelName = item.Name;
        BeginInvoke(() => { lblChannelTitle.Text = $"Канал: {_currentChannelName}"; RenderUsers(); });
        if (!_ws.IsConnected)
        {
            SetStatusBar("Нет соединения с сервером — канал не загружен");
            return;
        }
        try
        {
            await _ws.SendJsonAsync(new { type = "join", channel_id = _currentChannelId });
        }
        catch (Exception ex)
        {
            SetStatusBar($"Ошибка выбора канала: {ex.Message}");
        }
    }

    private async void ToggleVoice()
    {
        if (_voiceJoined)
        {
            EndVoice();
            return;
        }
        if (_currentChannelId == 0)
        {
            ShowVoiceError("Сначала выберите канал");
            return;
        }
        if (_role == "guest")
        {
            ShowVoiceError("Голос доступен только участникам (member) и админам");
            return;
        }
        if (!_ws.IsConnected)
        {
            ShowVoiceError("Нет соединения с сервером — голос не будет транслироваться");
            return;
        }
        AudioPipeline? audio = null;
        try
        {
            audio = new AudioPipeline(_ws);
            audio.NoiseSuppressionEnabled = _settings.NoiseSuppression;
            audio.VoiceChainEnabled = _settings.VoiceChain;
            audio.ApplyPreset(_settings.MicPreset);
            audio.OnLevel += OnMicLevel;
            audio.Start(_settings.MicDeviceId, _settings.SpkDeviceId);
            _audio = audio;
            _voiceJoined = true;
            btnVoice.Text = "🎤 Покинуть голос";
            RefreshMuteButtons();
            lblVoiceState.ForeColor = Color.FromArgb(200, 200, 200);
            lblVoiceState.Text = $"Голос: 🔊 в канале «{_currentChannelName}» — тишина";
            // показываем фактические устройства — видно, что комбо заполнены и что реально используется
            string micName = DeviceNameById(audio.ActualMicDeviceId, AudioPipeline.EnumerateCaptureDevices());
            string spkName = DeviceNameById(audio.ActualSpkDeviceId, AudioPipeline.EnumerateRenderDevices());
            SetStatusBar($"Вы в канале «{_currentChannelName}» · микрофон: {micName} · динамик: {spkName}");
        }
        catch (Exception ex)
        {
            if (audio != null)
            {
                audio.OnLevel -= OnMicLevel;
                try { audio.Dispose(); } catch { }
            }
            _audio = null;
            _voiceJoined = false;
            pbrMic.Value = 0;
            btnVoice.Text = "🎤 Присоединиться к голосу";
            RefreshMuteButtons();
            ShowVoiceError($"Ошибка аудио: {ex.Message}");
        }
    }

    /// <summary>Stops audio (capture + playback) and resets the voice UI.</summary>
    private void EndVoice(string? error = null)
    {
        var audio = _audio;
        _audio = null;
        _voiceJoined = false;
        if (audio != null)
        {
            audio.OnLevel -= OnMicLevel;
            try { audio.Dispose(); } catch { }
        }
        pbrMic.Value = 0;
        btnVoice.Text = "🎤 Присоединиться к голосу";
        RefreshMuteButtons();
        if (error != null)
        {
            lblVoiceState.ForeColor = Color.FromArgb(240, 90, 90);
            lblVoiceState.Text = $"Голос: {error}";
            SetStatusBar(error);
        }
        else
        {
            lblVoiceState.ForeColor = Color.FromArgb(200, 200, 200);
            lblVoiceState.Text = "Голос: вы не в канале";
        }
    }

    private void ShowVoiceError(string text)
    {
        lblVoiceState.ForeColor = Color.FromArgb(240, 90, 90);
        lblVoiceState.Text = $"Голос: {text}";
        SetStatusBar(text);
    }

    /// <summary>VU-индикатор: показывает, идёт ли речь с микрофона (троттлинг ~16 к/с).</summary>
    /// <summary>Mute buttons reflect pipeline state; enabled only while voice is joined.</summary>
    /// <summary>Заполняет комбо устройств: «(по умолчанию)» + активные WASAPI-устройства.
    /// Текущий выбор из settings подсвечивается; если устройства нет в списке — фоллбэк на дефолт.</summary>
    private void PopulateDeviceCombos()
    {
        FillDeviceCombo(cboMicDevice, AudioPipeline.EnumerateCaptureDevices(), _settings.MicDeviceId, DefaultDeviceId(NAudio.CoreAudioApi.DataFlow.Capture));
        FillDeviceCombo(cboSpkDevice, AudioPipeline.EnumerateRenderDevices(), _settings.SpkDeviceId, DefaultDeviceId(NAudio.CoreAudioApi.DataFlow.Render));
    }

    private static string? DefaultDeviceId(NAudio.CoreAudioApi.DataFlow flow)
    {
        try
        {
            using var e = new NAudio.CoreAudioApi.MMDeviceEnumerator();
            return e.GetDefaultAudioEndpoint(flow, NAudio.CoreAudioApi.Role.Multimedia).ID;
        }
        catch { return null; }
    }

    private void FillDeviceCombo(ComboBox combo, List<(string Id, string Name)> devices, string savedId, string? defaultId)
    {
        combo.Items.Clear();
        if (devices.Count == 0)
        {
            combo.Items.Add("— нет активных устройств —");
            combo.SelectedIndex = 0;
            return;
        }
        combo.Items.Add("(по умолчанию)");
        foreach (var (id, name) in devices)
        {
            // короткое имя в комбо (колонка узкая), полный список — в выпадающем (320px)
            string shortName = name.Length > 26 ? name[..24] + "…" : name;
            combo.Items.Add(name == defaultId ? $"{shortName} ★" : shortName);
        }
        // сохранённый ID ищем по позиции: список идёт в том же порядке, что и devices
        int idx = 0;
        if (!string.IsNullOrWhiteSpace(savedId))
        {
            for (int i = 0; i < devices.Count; i++)
                if (devices[i].Id == savedId) { idx = i + 1; break; }
        }
        combo.SelectedIndex = Math.Min(idx, combo.Items.Count - 1);
    }

    private static string DeviceNameById(string? id, List<(string Id, string Name)> devices)
    {
        if (string.IsNullOrWhiteSpace(id)) return "(по умолчанию)";
        foreach (var (devId, name) in devices)
            if (devId == id) return name;
        return "(неизвестное устройство)";
    }

    /// <summary>Смена устройства в комбо: сохраняем ID и, если голос активен, пересоздаём пайплайн.</summary>
    /// <summary>Смена пресета: сохраняем и, если голос активен, применяем живьём.</summary>
    private void OnPresetChanged()
    {
        // индекс 0 = «цепочка выкл» (единый комбо вместо отдельной кнопки — интерфейс не усложняем)
        _settings.VoiceChain = cboPreset.SelectedIndex != 0;
        _settings.MicPreset = cboPreset.SelectedIndex switch
        {
            1 => "dynamic",
            2 => "condenser",
            4 => "radio",
            _ => "neutral",
        };
        _settings.Save();
        if (_audio != null)
        {
            _audio.VoiceChainEnabled = _settings.VoiceChain;
            if (_settings.VoiceChain) _audio.ApplyPreset(_settings.MicPreset);
            SetStatusBar(_settings.VoiceChain ? $"Пресет микрофона: {_settings.MicPreset}" : "Голосовая цепочка выключена");
        }
    }

    private void OnDeviceComboChanged(bool mic)
    {
        var combo = mic ? cboMicDevice : cboSpkDevice;
        int sel = combo.SelectedIndex;
        string id = "";
        if (sel > 0)
        {
            // позиция sel-1 в списке устройств соответствует ID
            var devices = mic ? AudioPipeline.EnumerateCaptureDevices() : AudioPipeline.EnumerateRenderDevices();
            if (sel - 1 < devices.Count) id = devices[sel - 1].Id;
        }
        if (mic) _settings.MicDeviceId = id; else _settings.SpkDeviceId = id;
        _settings.Save();

        if (!_voiceJoined || _audio == null) return;
        // живой голос: перезапуск с новым устройством
        var old = _audio;
        _audio = null;
        try { old.OnLevel -= OnMicLevel; old.Dispose(); } catch { }
        _voiceJoined = false;
        pbrMic.Value = 0;
        btnVoice.Text = "🎤 Присоединиться к голосу";
        RefreshMuteButtons();
        try
        {
            var audio = new AudioPipeline(_ws);
            audio.NoiseSuppressionEnabled = _settings.NoiseSuppression;
            audio.VoiceChainEnabled = _settings.VoiceChain;
            audio.ApplyPreset(_settings.MicPreset);
            audio.OnLevel += OnMicLevel;
            audio.Start(_settings.MicDeviceId, _settings.SpkDeviceId);
            _audio = audio;
            _voiceJoined = true;
            btnVoice.Text = "🎤 Покинуть голос";
            RefreshMuteButtons();
            lblVoiceState.Text = $"Голос: 🔊 в канале «{_currentChannelName}» — устройство обновлено";
            SetStatusBar(mic ? "Микрофон переключён" : "Динамик переключён");
        }
        catch (Exception ex)
        {
            ShowVoiceError($"Не удалось переключить устройство: {ex.Message}");
        }
    }

    private void RefreshMuteButtons()
    {
        bool joined = _voiceJoined && _audio != null;
        btnMicMute.Enabled = joined;
        btnSpkMute.Enabled = joined;
        cboMicDevice.Enabled = joined;
        cboSpkDevice.Enabled = joined;
        bool micMuted = _audio?.MicMuted ?? false;
        bool spkMuted = _audio?.SpeakerMuted ?? false;
        // иконка меняет состояние, цвет дублирует: зелёный=вкл, красный=выкл, серый=не в канале
        btnMicMute.Text = micMuted ? "🚫" : "🎤";
        btnMicMute.BackColor = joined
            ? (micMuted ? Color.FromArgb(150, 60, 60) : Color.FromArgb(40, 167, 69))
            : Color.FromArgb(120, 120, 120);
        toolTipMic.SetToolTip(btnMicMute, micMuted ? "Микрофон ВЫКЛ (Ctrl+Alt+M)" : "Микрофон вкл (Ctrl+Alt+M)");
        btnSpkMute.Text = spkMuted ? "🔇" : "🔊";
        btnSpkMute.BackColor = joined
            ? (spkMuted ? Color.FromArgb(150, 60, 60) : Color.FromArgb(23, 162, 184))
            : Color.FromArgb(120, 120, 120);
        toolTipSpk.SetToolTip(btnSpkMute, spkMuted ? "Динамик ВЫКЛ (Ctrl+Alt+S)" : "Динамик вкл (Ctrl+Alt+S)");
        bool noiseOn = _audio?.NoiseSuppressionEnabled ?? _settings.NoiseSuppression;
        btnNoiseMute.Enabled = joined;
        btnNoiseMute.Text = noiseOn ? "🧹" : "🚫";
        // выкл-состояние шумодава — тёмно-серый (контрастнее зелёного/красного соседей)
        btnNoiseMute.BackColor = joined && noiseOn ? Color.FromArgb(40, 167, 69) : Color.FromArgb(85, 89, 94);
        toolTipNoise.SetToolTip(btnNoiseMute, noiseOn ? "Шумодав ВКЛ (Ctrl+Alt+N)" : "Шумодав ВЫКЛ (Ctrl+Alt+N)");
    }

    private void ToggleMicMute()
    {
        if (_audio == null) return;
        _audio.MicMuted = !_audio.MicMuted;
        RefreshMuteButtons();
        if (_audio.MicMuted)
        {
            pbrMic.Value = 0;
            lblVoiceState.ForeColor = Color.FromArgb(230, 120, 120);
            lblVoiceState.Text = "Голос: 🚫 микрофон выключен — вас не слышно";
        }
        else
        {
            lblVoiceState.ForeColor = Color.FromArgb(200, 200, 200);
            lblVoiceState.Text = $"Голос: 🔊 в канале «{_currentChannelName}» — тишина";
        }
    }

    private void ToggleSpeakerMute()
    {
        if (_audio == null) return;
        _audio.SpeakerMuted = !_audio.SpeakerMuted;
        RefreshMuteButtons();
        SetStatusBar(_audio.SpeakerMuted ? "Звук других участников выключен" : "Звук участников включён");
    }

    private void ToggleNoiseSuppression()
    {
        if (_audio == null) return;
        _audio.NoiseSuppressionEnabled = !_audio.NoiseSuppressionEnabled;
        _settings.NoiseSuppression = _audio.NoiseSuppressionEnabled;
        _settings.Save();
        RefreshMuteButtons();
        SetStatusBar(_audio.NoiseSuppressionEnabled
            ? "Шумодав включён"
            : "Шумодав выключен — микрофон в исходном виде");
    }

    private void OnMicLevel(float level)
    {
        var now = DateTime.UtcNow;
        if ((now - _lastLevelUi).TotalMilliseconds < 60) return;
        _lastLevelUi = now;
        PostToUi(() =>
        {
            var audio = _audio;
            if (!_voiceJoined || audio == null) return;
            if (audio.MicMuted) { pbrMic.Value = 0; return; } // mute: meter frozen at zero
            pbrMic.Value = Math.Min(100, (int)(level * 100));
            lblVoiceState.Text = level > 0.1f
                ? $"Голос: 🎤 вы говорите — «{_currentChannelName}»"
                : $"Голос: 🔊 в канале «{_currentChannelName}» — тишина";
        });
    }

    private async Task SendMessage()
    {
        var text = txtMsg.Text.Trim();
        if (text.Length == 0 || !_ws.IsConnected) return;
        try
        {
            await _ws.SendJsonAsync(new { type = "chat", text });
            txtMsg.Clear();
        }
        catch (Exception ex)
        {
            SetStatusBar($"Сообщение не отправлено: {ex.Message}");
        }
    }

    private async Task DoLogin(bool isRegister)
    {
        if (_authBusy) return;
        var username = txtUsername.Text.Trim();
        var password = txtPassword.Text;
        if (username.Length == 0 || password.Length == 0)
        {
            SetHeaderStatus("Введите имя и пароль");
            return;
        }
        _authBusy = true;
        btnLogin.Enabled = btnRegister.Enabled = false;
        try
        {
            SaveServerAddress(cboServer.Text.Trim());
            _settings.Username = username;
            _settings.Save();

            if (isRegister)
            {
                try
                {
                    await ServerApi.RegisterAsync(_settings.ServerAddress, username, password);
                }
                catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Conflict)
                {
                    // Username already exists: fall through to login with the given password.
                }
                catch (HttpRequestException ex)
                {
                    SetHeaderStatus("Регистрация не удалась");
                    SetStatusBar(ex.Message);
                    return;
                }
            }
            var login = await ServerApi.LoginAsync(_settings.ServerAddress, username, password);

            // Refresh-токен сохраняем — следующий запуск без ввода пароля.
            _settings.ApiToken = login.Token;
            _settings.RefreshToken = login.RefreshToken;
            _settings.Save();

            ApplySession(login.Token, login.Role, login.Protected == 1);
            txtPassword.Clear();
            _autoReconnect = false;
            _reconnectAttempts = 0;
            await ConnectWs();
        }
        catch (Exception ex)
        {
            SetHeaderStatus("Ошибка входа");
            SetStatusBar(ex.Message);
        }
        finally
        {
            _authBusy = false;
            btnLogin.Enabled = btnRegister.Enabled = true;
        }
    }

    #endregion

    #region lifecycle

    /// <summary>Двойной клик по границе сплиттера = свернуть колонку в ноль /
    /// вернуть её сохранённую ширину (автосайз как в IDE).</summary>
    private void ToggleSplitCollapse(SplitContainer sc, int restorePx, bool rightSide, Point p)
    {
        if (!InSplitter(sc, p)) return;
        bool isCollapsed = rightSide
            ? sc.SplitterDistance >= sc.Width - sc.SplitterWidth
            : sc.SplitterDistance <= 0;
        if (isCollapsed)
        {
            int dist = rightSide ? sc.Width - restorePx : restorePx;
            sc.SplitterDistance = Math.Clamp(dist, 1, sc.Width - sc.SplitterWidth - 1);
        }
        else
        {
            sc.SplitterDistance = rightSide ? sc.Width - sc.SplitterWidth : 0;
        }
    }

    private static bool InSplitter(SplitContainer sc, Point p) =>
        sc.Orientation == Orientation.Vertical
            ? p.X >= sc.SplitterDistance && p.X < sc.SplitterDistance + sc.SplitterWidth
            : p.Y >= sc.SplitterDistance && p.Y < sc.SplitterDistance + sc.SplitterWidth;

    /// <summary>Восстановление габаритов/позиции/maximize и раскладки колонок с клампами.</summary>
    private void RestoreGeometry()
    {
        MinimumSize = new Size(900, 600);
        Rectangle wa = SystemInformation.WorkingArea;
        int w = Math.Clamp(_settings.WindowWidth, 900, Math.Max(900, wa.Width));
        int h = Math.Clamp(_settings.WindowHeight, 600, Math.Max(600, wa.Height));
        Size = new Size(w, h);
        if (_settings.WindowX >= 0 && _settings.WindowY >= 0)
        {
            Location = new Point(
                Math.Clamp(_settings.WindowX, wa.Left - w + 120, wa.Right - 120),
                Math.Clamp(_settings.WindowY, wa.Top - h + 60, wa.Bottom - 60));
        }
        if (_settings.WindowMaximized) WindowState = FormWindowState.Maximized;
    }

    private void RestoreSplits()
    {
        try
        {
            int outerW = _splitOuter.Width;
            _splitOuter.SplitterDistance = Math.Clamp(_settings.LeftSplit, 140, Math.Min(500, outerW - 240));
            int innerW = _splitInner.Width;
            int minRight = Math.Min(140, innerW - 200);
            int maxRight = Math.Min(420, innerW - 200);
            int right = Math.Clamp(_settings.RightSplit, minRight, Math.Max(minRight, maxRight));
            _splitInner.SplitterDistance = Math.Clamp(innerW - right, 200, innerW - 140);
        }
        catch { }
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_hotkeysRegistered && IsHandleCreated)
        {
            try { UnregisterHotKey(Handle, HK_VOICE); UnregisterHotKey(Handle, HK_MIC); UnregisterHotKey(Handle, HK_SPK); UnregisterHotKey(Handle, HK_NOISE); } catch { }
            _hotkeysRegistered = false;
        }
        var audio = _audio;
        _audio = null;
        if (audio != null)
        {
            audio.OnLevel -= OnMicLevel;
            try { audio.Dispose(); } catch { }
        }
        _ws.Disconnect();
        if (WindowState == FormWindowState.Normal)
        {
            _settings.WindowWidth = Width;
            _settings.WindowHeight = Height;
            _settings.WindowX = Location.X;
            _settings.WindowY = Location.Y;
            _settings.WindowMaximized = false;
        }
        else if (WindowState == FormWindowState.Maximized)
        {
            // при maximize не затираем оконную геометрию — только флаг состояния;
            // minimized (закрытие из трея/панели) не меняет ни геометрию, ни флаг
            _settings.WindowMaximized = true;
        }
        _settings.LeftSplit = _splitOuter.SplitterDistance;
        _settings.RightSplit = Math.Max(0, _splitInner.Width - _splitInner.SplitterDistance);
        _settings.Save();
        base.OnFormClosing(e);
    }

    private static List<(string Username, string Role, int Protected)> ParseUsers(JsonElement arr)
    {
        var list = new List<(string, string, int)>();
        foreach (var e in arr.EnumerateArray())
            list.Add((
                e.GetProperty("username").GetString() ?? "",
                e.GetProperty("role").GetString() ?? "",
                e.TryGetProperty("protected", out var pr) ? pr.GetInt32() : 0
            ));
        return list;
    }

    private static List<(string Username, string Role, int Protected, int ChannelId)> ParseAll(JsonElement arr)
    {
        var list = new List<(string, string, int, int)>();
        foreach (var e in arr.EnumerateArray())
        {
            int cid = 0;
            if (e.TryGetProperty("channel_id", out var c) && c.ValueKind != JsonValueKind.Null) cid = c.GetInt32();
            list.Add((
                e.GetProperty("username").GetString() ?? "",
                e.GetProperty("role").GetString() ?? "",
                e.TryGetProperty("protected", out var pr) ? pr.GetInt32() : 0,
                cid
            ));
        }
        return list;
    }

    /// <summary>Member view: участники текущего канала, сгруппированные по ролям
    /// (Admin / Member / Guest / вне канала). Admin view: все онлайн, сгруппированные
    /// по каналам + «вне канала». Группа — заголовок-строка (не кликабельна),
    /// юзеры под ней — короткие имена без дублирования роли в каждой строке.</summary>
    private void RenderUsers()
    {
        lstUsers.Items.Clear();
        _userEntries.Clear();
        _userGroupRows.Clear();

        void AddUser(string uname, string role, int prot, string suffix)
        {
            // суффикс (канал) показываем только когда он значим — в admin-виде
            lstUsers.Items.Add(suffix.Length > 0 ? $"{uname} — {suffix}" : uname);
            _userEntries.Add((uname, role, prot));
            _userGroupRows.Add(lstUsers.Items.Count - 1);
        }

        if (_role == "admin" && _allOnline != null)
        {
            // группировка по каналам: каждый канал — заголовок, юзеры под ним
            var byChannel = _allOnline.GroupBy(u => u.ChannelId)
                .OrderBy(g => g.Key == 0 ? int.MaxValue : g.Key);
            foreach (var grp in byChannel)
            {
                string header = grp.Key == 0 ? "Вне канала" : ChannelName(grp.Key);
                lstUsers.Items.Add($"▾ {header} ({grp.Count()})");
                _userGroupRows.Add(lstUsers.Items.Count - 1);
                foreach (var (uname, role, prot, cid) in grp)
                    AddUser(uname, role, prot, "");
            }
        }
        else if (_currentChannelId > 0 && _channelUsers.TryGetValue(_currentChannelId, out var us))
        {
            // группировка по ролям: Admin сверху, потом Member, Guest
            var order = new[] { "admin", "member", "guest" };
            foreach (var role in order)
            {
                var grp = us.Where(u => u.Role == role).ToList();
                if (grp.Count == 0) continue;
                lstUsers.Items.Add($"▾ {RoleLabel(role)} ({grp.Count})");
                _userGroupRows.Add(lstUsers.Items.Count - 1);
                foreach (var (uname, r, prot) in grp)
                    AddUser(uname, r, prot, "");
            }
        }
    }

    private static string RoleLabel(string role) => role switch
    {
        "admin" => "Админы",
        "member" => "Участники",
        "guest" => "Гости",
        _ => role,
    };

    // ---- context menus: channels (rename/delete) and users (promote/demote) ----

    private void OnChannelMouseUp(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Right) return;
        int idx = lstChannels.IndexFromPoint(e.Location);
        if (idx < 0 || idx >= _channels.Count) return;
        _ctxChannelId = _channels[idx].Id;

        var menu = new ContextMenuStrip();
        if (_role == "admin")
        {
            var rename = new ToolStripMenuItem("Переименовать канал…");
            rename.Click += async (_, _) => await RenameViaMenu();
            menu.Items.Add(rename);

            var del = new ToolStripMenuItem("Удалить канал");
            // первый канал и последний оставшийся — не удаляемые
            del.Enabled = _ctxChannelId != 1 && _channels.Count > 1;
            del.Click += async (_, _) => await DeleteChannelViaMenu();
            menu.Items.Add(del);
        }
        if (menu.Items.Count == 0) return;
        menu.Closed += (_, _) => menu.Dispose();
        menu.Show(lstChannels, e.Location);
    }

    private async Task CreateChannelViaButton()
    {
        try
        {
            var ch = await ServerApi.CreateChannelAsync(_settings.ServerAddress, _token, "новый канал");
            SetStatusBar($"Канал создан: {ch.Name} — переименуйте его по правому клику");
        }
        catch (Exception ex)
        {
            SetStatusBar($"Ошибка создания канала: {ex.Message}");
        }
    }

    private async Task RenameViaMenu()
    {
        var current = "";
        foreach (var c in _channels) if (c.Id == _ctxChannelId) current = c.Name;
        var name = PromptDialog.Ask(this, "Переименовать канал", "Новое имя канала:", current);
        if (name == null) return;
        name = name.Trim();
        if (name.Length == 0 || name.Length > 64) { SetStatusBar("Имя канала: 1-64 символа"); return; }
        try
        {
            var channel = await ServerApi.RenameChannelAsync(_settings.ServerAddress, _token, _ctxChannelId, name);
            for (int i = 0; i < _channels.Count; i++)
                if (_channels[i].Id == channel.Id) _channels[i] = channel;
            if (_currentChannelId == channel.Id) _currentChannelName = channel.Name;
            RenderChannelList();
            SetStatusBar($"Канал переименован: {channel.Name}");
        }
        catch (Exception ex)
        {
            SetStatusBar($"Ошибка переименования: {ex.Message}");
        }
    }

    private async Task DeleteChannelViaMenu()
    {
        var name = "";
        foreach (var c in _channels) if (c.Id == _ctxChannelId) name = c.Name;
        var answer = MessageBox.Show(
            this, $"Удалить канал «{name}» и все его сообщения?", "Удаление канала",
            MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
        if (answer != DialogResult.Yes) return;
        try
        {
            await ServerApi.DeleteChannelAsync(_settings.ServerAddress, _token, _ctxChannelId);
            SetStatusBar($"Канал «{name}» удалён");
        }
        catch (Exception ex)
        {
            SetStatusBar($"Ошибка удаления: {ex.Message}");
        }
    }

    private void OnUserMouseUp(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Right) return;
        int idx = lstUsers.IndexFromPoint(e.Location);
        // строки-заголовки групп пропускаем: ищем ближайшего юзера ниже
        while (idx >= 0 && _userGroupRows.Contains(idx)) idx++;
        if (idx < 0 || idx >= _userEntries.Count) return;
        var target = _userEntries[idx];

        var menu = new ContextMenuStrip();
        // promote member/guest -> admin: любой админ
        if (_role == "admin" && target.Role != "admin" && target.Protected == 0)
        {
            var promote = new ToolStripMenuItem($"Сделать {target.Username} админом");
            promote.Click += async (_, _) => await SetRoleViaMenu(target.Username, "admin");
            menu.Items.Add(promote);
        }
        // owner (protected admin) can switch non-admin roles: guest <-> member
        if (_actorProtected && target.Role != "admin" && target.Protected == 0)
        {
            if (target.Role != "member")
            {
                var toMember = new ToolStripMenuItem($"Сделать {target.Username} member");
                toMember.Click += async (_, _) => await SetRoleViaMenu(target.Username, "member");
                menu.Items.Add(toMember);
            }
            if (target.Role != "guest")
            {
                var toGuest = new ToolStripMenuItem($"Сделать {target.Username} guest");
                toGuest.Click += async (_, _) => await SetRoleViaMenu(target.Username, "guest");
                menu.Items.Add(toGuest);
            }
        }
        // demote admin -> member/guest: только владелец (protected Admin)
        if (_actorProtected && target.Role == "admin" && target.Protected == 0)
        {
            var toMember = new ToolStripMenuItem($"Понизить {target.Username} до member");
            toMember.Click += async (_, _) => await SetRoleViaMenu(target.Username, "member");
            menu.Items.Add(toMember);
            var toGuest = new ToolStripMenuItem($"Понизить {target.Username} до guest");
            toGuest.Click += async (_, _) => await SetRoleViaMenu(target.Username, "guest");
            menu.Items.Add(toGuest);
        }
        if (menu.Items.Count == 0) return;
        menu.Closed += (_, _) => menu.Dispose();
        menu.Show(lstUsers, e.Location);
    }

    private async Task SetRoleViaMenu(string username, string role)
    {
        try
        {
            var user = await ServerApi.SetRoleAsync(_settings.ServerAddress, _token, username, role);
            SetStatusBar($"{user.Username} → {user.Role}");
        }
        catch (Exception ex)
        {
            SetStatusBar($"Ошибка смены роли: {ex.Message}");
        }
    }

    private string ChannelName(int id)
    {
        foreach (var c in _channels) if (c.Id == id) return c.Name;
        return "?";
    }

    private sealed record ChannelItem(int Id, string Name)
    {
        public override string ToString() => Name;
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        RestoreSplits();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if ((keyData & Keys.Modifiers) == Keys.Control && keyData == (Keys.Control | Keys.W))
        {
            Close();
            return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    #endregion
}
