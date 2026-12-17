using System.Diagnostics;

namespace GameAccelerator;

/// <summary>添加自定义游戏/服务窗口（规则可直接粘贴，可选自定义图片 / 进程名）</summary>
public class AddGameForm : Form
{
    private readonly TextBox _txtKey = new() { Location = new Point(100, 18), Size = new Size(400, 26) };
    private readonly TextBox _txtName = new() { Location = new Point(100, 52), Size = new Size(400, 26) };
    private readonly TextBox _txtIcon = new() { Location = new Point(100, 86), Size = new Size(200, 26), Text = "🎮" };
    private readonly TextBox _txtProcs = new()
    {
        Location = new Point(100, 120), Size = new Size(340, 26),
        PlaceholderText = "如 TslGame.exe, BEService.exe（多个用逗号分隔）"
    };
    private readonly PictureBox _picPreview = new()
    {
        Location = new Point(510, 12), Size = new Size(72, 72),
        SizeMode = PictureBoxSizeMode.Zoom, BorderStyle = BorderStyle.FixedSingle,
        BackColor = Color.White
    };
    private readonly TextBox _txtRules = new()
    {
        Location = new Point(14, 216), Size = new Size(572, 250), Multiline = true,
        Font = new Font("Consolas", 9), ScrollBars = ScrollBars.Vertical
    };
    private string? _imagePath;

    // 注意：不要用 Name / Icon 作属性名，否则会隐藏基类 Form.Name / Form.Icon
    public string GameKey => _txtKey.Text.Trim();
    public string GameName => _txtName.Text.Trim();
    public string GameIcon => _txtIcon.Text.Trim();
    public string RuleContent => _txtRules.Text;
    public string? ImagePath => _imagePath;

    /// <summary>进程名列表（逗号 / 分号 / 换行分隔）</summary>
    public List<string> ProcessNames => _txtProcs.Text
        .Split(new[] { ',', '，', ';', '；', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries)
        .Select(x => x.Trim())
        .Where(x => x.Length > 0)
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    public AddGameForm(AccelItem? existing = null, string existingRules = "")
    {
        var editing = existing != null;
        Text = editing ? "编辑游戏 / 服务" : "添加游戏 / 服务";
        Size = new Size(620, 580);
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false; MaximizeBox = false;

        Controls.Add(new Label { Text = "代号 (英文，如 VALORANT):", Location = new Point(14, 22), Size = new Size(85, 24) });
        Controls.Add(_txtKey);
        Controls.Add(new Label { Text = "显示名称:", Location = new Point(14, 56), Size = new Size(85, 24) });
        Controls.Add(_txtName);
        Controls.Add(new Label { Text = "图标 (emoji):", Location = new Point(14, 90), Size = new Size(85, 24) });
        Controls.Add(_txtIcon);

        // ---- 进程名（推荐）----
        Controls.Add(new Label { Text = "进程名 (推荐):", Location = new Point(14, 124), Size = new Size(85, 24) });
        Controls.Add(_txtProcs);
        var btnPickProc = new Button { Text = "从运行中的程序选择...", Location = new Point(450, 118), Size = new Size(150, 28) };
        btnPickProc.Click += BtnPickProcess_Click;
        Controls.Add(btnPickProc);
        Controls.Add(new Label
        {
            Text = "★ 游戏/客户端：填进程名最可靠（点右侧按钮从运行中的程序里选）。网站/在线服务：进程名留空，在下面填域名规则。",
            Location = new Point(14, 150), Size = new Size(590, 18), ForeColor = Color.FromArgb(0, 120, 200)
        });

        var btnPickImage = new Button { Text = "选择图片...", Location = new Point(310, 86), Size = new Size(100, 26) };
        btnPickImage.Click += BtnPickImage_Click;
        Controls.Add(btnPickImage);
        Controls.Add(_picPreview);
        Controls.Add(new Label
        {
            Text = "（可选）选一张 64x64 或正方形图片，如游戏封面 / logo；不选则用 emoji",
            Location = new Point(14, 174), Size = new Size(570, 18), ForeColor = Color.Gray
        });

        Controls.Add(new Label
        {
            Text = "规则内容（网站类必填；游戏类可留空）：每行一条，如 DOMAIN-SUFFIX,youtube.com：",
            Location = new Point(14, 196), Size = new Size(570, 18)
        });
        Controls.Add(_txtRules);

        var ok = new Button { Text = editing ? "保存" : "添加", Location = new Point(430, 476), Size = new Size(80, 30) };
        ok.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(GameKey) || string.IsNullOrWhiteSpace(GameName))
            {
                MessageBox.Show("代号和显示名称必填");
                return;
            }
            if (ProcessNames.Count == 0 && string.IsNullOrWhiteSpace(RuleContent))
            {
                MessageBox.Show("两种填法任选一种：\n\n" +
                    "· 游戏/客户端 → 填「进程名」（点右侧按钮选）\n" +
                    "· 网站/在线服务 → 进程名留空，在「规则内容」里填域名规则，如：\n" +
                    "    DOMAIN-SUFFIX,example.com",
                    "缺少匹配条件");
                return;
            }
            DialogResult = DialogResult.OK;
            Close();
        };
        var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, Location = new Point(520, 476), Size = new Size(80, 30) };
        Controls.AddRange(new Control[] { ok, cancel });
        AcceptButton = ok; CancelButton = cancel;

        // 编辑模式：预填现有内容。代号不可改（它是规则文件名 / games.json 里的标识）
        if (editing)
        {
            _txtKey.Text = existing!.Key;
            _txtKey.ReadOnly = true;
            _txtKey.BackColor = Color.FromArgb(235, 235, 235);
            _txtName.Text = existing.Name;
            _txtIcon.Text = existing.Icon;
            _txtProcs.Text = string.Join(", ", existing.ProcessNames);
            _txtRules.Text = existingRules;
            if (!string.IsNullOrEmpty(existing.ImageFile))
            {
                var p = Path.Combine(RulesCatalog.ImagesDir, existing.ImageFile);
                if (File.Exists(p)) { try { _picPreview.Image = Image.FromFile(p); } catch { } }
            }
        }
    }

    private void BtnPickProcess_Click(object? sender, EventArgs e)
    {
        using var picker = new ProcessPickerForm();
        if (picker.ShowDialog(this) != DialogResult.OK || picker.Selected.Count == 0) return;
        _txtProcs.Text = string.Join(", ", picker.Selected);
    }

    private void BtnPickImage_Click(object? sender, EventArgs e)
    {
        using var ofd = new OpenFileDialog
        {
            Title = "选择游戏图片",
            Filter = "图片文件|*.png;*.jpg;*.jpeg;*.bmp;*.gif|所有文件|*.*"
        };
        if (ofd.ShowDialog() != DialogResult.OK) return;
        try
        {
            _imagePath = ofd.FileName;
            _picPreview.Image?.Dispose();
            _picPreview.Image = Image.FromFile(ofd.FileName);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"图片加载失败: {ex.Message}");
            _imagePath = null;
        }
    }
}

/// <summary>从当前运行的进程里勾选要加速的程序</summary>
public class ProcessPickerForm : Form
{
    public List<string> Selected { get; } = new();

    public ProcessPickerForm()
    {
        Text = "选择要加速的程序（勾选后点确定）";
        Size = new Size(440, 580);
        StartPosition = FormStartPosition.CenterParent;
        MinimizeBox = false;
        FormBorderStyle = FormBorderStyle.SizableToolWindow;

        var list = new CheckedListBox
        {
            Dock = DockStyle.Fill,
            CheckOnClick = true,
            Font = new Font("Consolas", 9),
            IntegralHeight = false,
            Sorted = true
        };

        var names = new List<string>();
        foreach (var p in Process.GetProcesses())
        {
            try { names.Add(p.ProcessName + ".exe"); }
            catch { }
            finally { p.Dispose(); }
        }
        foreach (var n in names.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x, StringComparer.OrdinalIgnoreCase))
            list.Items.Add(n);

        var tip = new Label
        {
            Dock = DockStyle.Top, Height = 40, Padding = new Padding(8, 6, 8, 0),
            Text = $"共 {list.Items.Count} 个运行中的程序。游戏建议勾选主进程和反作弊进程。",
            ForeColor = Color.Gray
        };

        var ok = new Button { Text = "确定", Dock = DockStyle.Bottom, Height = 34, DialogResult = DialogResult.OK };
        var cancel = new Button { Text = "取消", Dock = DockStyle.Bottom, Height = 34, DialogResult = DialogResult.Cancel };

        Controls.Add(list);
        Controls.Add(tip);
        Controls.Add(cancel);
        Controls.Add(ok);

        AcceptButton = ok;
        CancelButton = cancel;

        ok.Click += (_, _) =>
        {
            Selected.Clear();
            foreach (var item in list.CheckedItems)
                if (item?.ToString() is { Length: > 0 } s) Selected.Add(s);
        };
    }
}
