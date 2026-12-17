namespace GameAccelerator;

/// <summary>手动节点的字段编辑器：选协议 → 填字段 → 生成链接</summary>
public class NodeEditForm : Form
{
    private static readonly string[] Types = { "ss", "vmess", "vless", "trojan", "hysteria2", "tuic", "wireguard", "socks5", "http" };

    private readonly ComboBox _cmbType = new() { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(90, 14), Size = new Size(160, 26) };
    private readonly TextBox _txtName = new() { Location = new Point(90, 48), Size = new Size(360, 26) };
    private readonly TextBox _txtServer = new() { Location = new Point(90, 82), Size = new Size(240, 26) };
    private readonly TextBox _txtPort = new() { Location = new Point(390, 82), Size = new Size(60, 26) };
    private readonly TextBox _txtPassword = new() { Location = new Point(90, 116), Size = new Size(360, 26), UseSystemPasswordChar = false };
    private readonly TextBox _txtUuid = new() { Location = new Point(90, 150), Size = new Size(360, 26) };
    private readonly TextBox _txtCipher = new() { Location = new Point(90, 184), Size = new Size(160, 26), PlaceholderText = "如 aes-256-gcm / auto" };
    private readonly TextBox _txtSni = new() { Location = new Point(90, 218), Size = new Size(240, 26), PlaceholderText = "TLS 域名（可留空）" };
    private readonly CheckBox _chkTls = new() { Text = "启用 TLS", Location = new Point(350, 218), Size = new Size(100, 24) };
    private readonly ComboBox _cmbNet = new() { DropDownStyle = ComboBoxStyle.DropDownList, Location = new Point(90, 252), Size = new Size(120, 26) };
    private readonly TextBox _txtPath = new() { Location = new Point(90, 286), Size = new Size(360, 26), PlaceholderText = "ws 路径（如 /ws）" };
    private readonly TextBox _txtHost = new() { Location = new Point(90, 320), Size = new Size(360, 26), PlaceholderText = "ws Host（可留空）" };

    private readonly Label _lblPassword = new() { Text = "密码:", Location = new Point(14, 120), Size = new Size(70, 22) };

    // ---- WireGuard 专用字段（mihomo 的 wireguard 出站要的是密钥对 + 本机隧道地址，
    //      不是账号密码，所以单独一块面板，选中 wireguard 时才显示）----
    private readonly Panel _pnlWg = new() { Location = new Point(0, 348), Size = new Size(486, 128), Visible = false };
    private readonly TextBox _txtWgPriv = new() { Location = new Point(90, 6), Size = new Size(370, 26), Font = new Font("Consolas", 9), PlaceholderText = "[Interface] PrivateKey" };
    private readonly TextBox _txtWgPub = new() { Location = new Point(90, 34), Size = new Size(370, 26), Font = new Font("Consolas", 9), PlaceholderText = "[Peer] PublicKey" };
    private readonly TextBox _txtWgIp = new() { Location = new Point(90, 62), Size = new Size(150, 26), PlaceholderText = "10.0.0.2/32" };
    private readonly TextBox _txtWgIpv6 = new() { Location = new Point(300, 62), Size = new Size(160, 26), PlaceholderText = "可留空" };
    private readonly TextBox _txtWgMtu = new() { Location = new Point(90, 90), Size = new Size(70, 26), PlaceholderText = "1420" };
    private readonly Button _btnOk = new() { Text = "确定", Location = new Point(300, 360), Size = new Size(80, 30), DialogResult = DialogResult.OK };
    private readonly Button _btnCancel = new() { Text = "取消", DialogResult = DialogResult.Cancel, Location = new Point(390, 360), Size = new Size(80, 30) };
    private readonly Label _lblUuid = new() { Text = "UUID:", Location = new Point(14, 154), Size = new Size(70, 22) };
    private readonly Label _lblCipher = new() { Text = "加密方式:", Location = new Point(14, 188), Size = new Size(70, 22) };
    private readonly Label _lblSni = new() { Text = "SNI:", Location = new Point(14, 222), Size = new Size(70, 22) };
    private readonly Label _lblNet = new() { Text = "传输层:", Location = new Point(14, 256), Size = new Size(70, 22) };
    private readonly Label _lblPath = new() { Text = "Path:", Location = new Point(14, 290), Size = new Size(70, 22) };
    private readonly Label _lblHost = new() { Text = "Host:", Location = new Point(14, 324), Size = new Size(70, 22) };

    public NodeInfo Node { get; private set; } = new();

    public NodeEditForm(NodeInfo? existing = null)
    {
        Text = existing == null ? "添加手动节点" : "编辑手动节点";
        Size = new Size(500, 430);
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = false; MaximizeBox = false;

        Controls.Add(new Label { Text = "协议类型:", Location = new Point(14, 18), Size = new Size(70, 22) });
        Controls.Add(_cmbType);
        Controls.Add(new Label { Text = "节点名:", Location = new Point(14, 52), Size = new Size(70, 22) });
        Controls.Add(_txtName);
        Controls.Add(new Label { Text = "服务器:", Location = new Point(14, 86), Size = new Size(70, 22) });
        Controls.Add(_txtServer);
        Controls.Add(new Label { Text = "端口:", Location = new Point(340, 86), Size = new Size(40, 22) });
        Controls.Add(_txtPort);

        foreach (var t in Types) _cmbType.Items.Add(t);
        _cmbNet.Items.AddRange(new object[] { "tcp", "ws", "grpc" });

        Controls.AddRange(new Control[] {
            _lblPassword, _txtPassword, _lblUuid, _txtUuid, _lblCipher, _txtCipher,
            _lblSni, _txtSni, _chkTls, _lblNet, _cmbNet, _lblPath, _txtPath, _lblHost, _txtHost
        });

        _pnlWg.Controls.AddRange(new Control[] {
            new Label { Text = "客户端私钥:", Location = new Point(14, 10), Size = new Size(70, 22) }, _txtWgPriv,
            new Label { Text = "服务端公钥:", Location = new Point(14, 38), Size = new Size(70, 22) }, _txtWgPub,
            new Label { Text = "本机 IP:", Location = new Point(14, 66), Size = new Size(70, 22) }, _txtWgIp,
            new Label { Text = "IPv6:", Location = new Point(250, 66), Size = new Size(45, 22) }, _txtWgIpv6,
            new Label { Text = "MTU:", Location = new Point(14, 94), Size = new Size(70, 22) }, _txtWgMtu
        });
        Controls.Add(_pnlWg);

        _cmbType.SelectedIndexChanged += (_, _) => UpdateVisibility();
        _cmbType.SelectedIndex = 0;

        Controls.AddRange(new Control[] { _btnOk, _btnCancel });
        AcceptButton = _btnOk; CancelButton = _btnCancel;

        _btnOk.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(_txtServer.Text) || !int.TryParse(_txtPort.Text, out var p) || p <= 0)
            {
                MessageBox.Show("服务器和端口必填");
                DialogResult = DialogResult.None;
                return;
            }
            Node = BuildNode();
            var link = NodeLinkBuilder.Build(Node);
            if (link == null || NodeParser.Parse(link) == null)
            {
                MessageBox.Show(Types[_cmbType.SelectedIndex] == "wireguard"
                    ? "WireGuard 需要完整填写：客户端私钥、服务端公钥、本机 IP（如 10.0.0.2/32）"
                    : "生成的链接校验失败，请检查字段（协议是否受支持）");
                DialogResult = DialogResult.None;
            }
        };

        if (existing != null) Fill(existing);
        UpdateVisibility();
    }

    private void Fill(NodeInfo n)
    {
        var idx = Array.IndexOf(Types, n.Type);
        _cmbType.SelectedIndex = idx >= 0 ? idx : 0;
        _txtName.Text = n.Name;
        _txtServer.Text = F(n, "server");
        _txtPort.Text = F(n, "port");
        _txtPassword.Text = F(n, "password");
        _txtUuid.Text = F(n, "uuid");
        _txtCipher.Text = F(n, "cipher");
        _txtWgPriv.Text = F(n, "private-key");
        _txtWgPub.Text = F(n, "public-key");
        _txtWgIp.Text = F(n, "ip");
        _txtWgIpv6.Text = F(n, "ipv6");
        _txtWgMtu.Text = F(n, "mtu");
        _txtSni.Text = n.Type is "trojan" or "hysteria2" ? F(n, "sni") : F(n, "servername");
        _chkTls.Checked = n.Fields.TryGetValue("tls", out var t) && t is true;
        var net = F(n, "network");
        if (!string.IsNullOrEmpty(net) && _cmbNet.Items.Contains(net)) _cmbNet.SelectedItem = net;
        else _cmbNet.SelectedIndex = 0;
        if (n.Fields.TryGetValue("ws-opts", out var wo) && wo is Dictionary<string, object> w)
        {
            if (w.TryGetValue("path", out var path)) _txtPath.Text = path?.ToString() ?? "";
            if (w.TryGetValue("headers", out var h) && h is Dictionary<string, object> hd && hd.TryGetValue("Host", out var host))
                _txtHost.Text = host?.ToString() ?? "";
        }
    }

    private static string F(NodeInfo n, string k) => n.Fields.TryGetValue(k, out var v) ? v?.ToString() ?? "" : "";

    private void UpdateVisibility()
    {
        var type = Types[_cmbType.SelectedIndex];
        bool needPassword = type is "ss" or "trojan" or "hysteria2" or "tuic" or "socks5" or "http";
        bool needUuid = type is "vmess" or "vless" or "tuic";
        bool needCipher = type is "ss" or "vmess";
        bool needTls = type is "vmess" or "vless";
        bool needNet = type is "vmess" or "vless";
        bool needSni = type is "vmess" or "vless" or "trojan" or "hysteria2" or "tuic";

        _lblPassword.Visible = _txtPassword.Visible = needPassword;
        _lblUuid.Visible = _txtUuid.Visible = needUuid;
        _lblCipher.Visible = _txtCipher.Visible = needCipher;
        _chkTls.Visible = needTls;
        _lblSni.Visible = _txtSni.Visible = needSni;
        _lblNet.Visible = _cmbNet.Visible = needNet;
        _lblPath.Visible = _txtPath.Visible = needNet;
        _lblHost.Visible = _txtHost.Visible = needNet;
        _chkTls.Location = new Point(350, 218);

        // WireGuard 的字段面板把表单撑高；切回其他协议时恢复原尺寸
        bool needWg = type == "wireguard";
        _pnlWg.Visible = needWg;
        int btnTop = needWg ? 492 : 360;
        _btnOk.Location = new Point(300, btnTop);
        _btnCancel.Location = new Point(390, btnTop);
        Height = needWg ? 580 : 430;
    }

    private NodeInfo BuildNode()
    {
        var type = Types[_cmbType.SelectedIndex];
        var f = new Dictionary<string, object>
        {
            ["server"] = _txtServer.Text.Trim(),
            ["port"] = int.TryParse(_txtPort.Text, out var p) ? p : (type == "wireguard" ? 51820 : 443),
            ["udp"] = true
        };

        switch (type)
        {
            case "ss":
                f["cipher"] = string.IsNullOrWhiteSpace(_txtCipher.Text) ? "aes-256-gcm" : _txtCipher.Text.Trim();
                f["password"] = _txtPassword.Text;
                break;
            case "vmess":
                f["uuid"] = _txtUuid.Text.Trim();
                f["alterId"] = 0;
                f["cipher"] = string.IsNullOrWhiteSpace(_txtCipher.Text) ? "auto" : _txtCipher.Text.Trim();
                AddTlsAndTransport(f, type);
                break;
            case "vless":
                f["uuid"] = _txtUuid.Text.Trim();
                AddTlsAndTransport(f, type);
                break;
            case "trojan":
                f["password"] = _txtPassword.Text;
                if (!string.IsNullOrWhiteSpace(_txtSni.Text)) f["sni"] = _txtSni.Text.Trim();
                break;
            case "hysteria2":
                f["password"] = _txtPassword.Text;
                if (!string.IsNullOrWhiteSpace(_txtSni.Text)) f["sni"] = _txtSni.Text.Trim();
                break;
            case "tuic":
                f["uuid"] = _txtUuid.Text.Trim();
                f["password"] = _txtPassword.Text;
                f["alpn"] = new List<object> { "h3" };
                break;
            case "wireguard":
                f["private-key"] = _txtWgPriv.Text.Trim();
                f["public-key"] = _txtWgPub.Text.Trim();
                if (!string.IsNullOrWhiteSpace(_txtWgIp.Text)) f["ip"] = _txtWgIp.Text.Trim();
                if (!string.IsNullOrWhiteSpace(_txtWgIpv6.Text)) f["ipv6"] = _txtWgIpv6.Text.Trim();
                if (int.TryParse(_txtWgMtu.Text, out var wgMtu) && wgMtu > 0) f["mtu"] = wgMtu;
                break;
            case "socks5":
            case "http":
                if (!string.IsNullOrWhiteSpace(_txtUuid.Text)) { /* noop */ }
                f["username"] = _txtName.Text.Trim().Length > 0 ? _txtUuid.Text.Trim() : _txtUuid.Text.Trim();
                f["username"] = _txtUuid.Text.Trim();   // 复用 UUID 框填用户名
                f["password"] = _txtPassword.Text;
                if (type == "http" && _chkTls.Checked) f["tls"] = true;
                break;
        }

        return new NodeInfo
        {
            Name = string.IsNullOrWhiteSpace(_txtName.Text) ? $"{type}节点" : _txtName.Text.Trim(),
            Type = type,
            Fields = f
        };
    }

    private void AddTlsAndTransport(Dictionary<string, object> f, string type)
    {
        if (_chkTls.Checked) f["tls"] = true;
        if (!string.IsNullOrWhiteSpace(_txtSni.Text))
            f[type == "vless" ? "servername" : "servername"] = _txtSni.Text.Trim();

        var net = _cmbNet.SelectedItem?.ToString() ?? "tcp";
        if (net != "tcp")
        {
            f["network"] = net;
            if (net == "ws")
            {
                var ws = new Dictionary<string, object>();
                if (!string.IsNullOrWhiteSpace(_txtPath.Text)) ws["path"] = _txtPath.Text.Trim();
                if (!string.IsNullOrWhiteSpace(_txtHost.Text))
                    ws["headers"] = new Dictionary<string, object> { ["Host"] = _txtHost.Text.Trim() };
                if (ws.Count > 0) f["ws-opts"] = ws;
            }
        }
    }
}
