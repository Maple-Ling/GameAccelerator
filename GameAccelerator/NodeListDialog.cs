namespace GameAccelerator;

/// <summary>
/// 节点列表「放大查看」窗口：一个更大的节点列表。
/// 数据与交互全部由 MainForm 注入/处理（选中、双击加速、点列头排序、删除），
/// 保证这里看到和操作的结果与主窗口的节点列表完全一致。
/// </summary>
internal sealed class NodeListDialog : Form
{
    public ScrollableListView List { get; }
    public Button DeleteButton { get; }
    public Button CloseButton { get; }

    public NodeListDialog(ImageList rowIcons)
    {
        Text = "节点列表（放大查看）";
        Size = new Size(980, 560);
        MinimumSize = new Size(780, 400);
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.Sizable;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;

        List = new ScrollableListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            MultiSelect = true,
            HideSelection = false,
            ShowItemToolTips = true,
            Font = new Font("Microsoft YaHei", 9),
            SmallImageList = rowIcons
        };
        // 列定义与主节点列表一致，只是更宽一些
        List.Columns.Add("节点", 320);
        List.Columns.Add("地区", 70);
        List.Columns.Add("TCP连通", 90);
        List.Columns.Add("HTTP(真连接)", 120);
        List.Columns.Add("UDP(游戏)", 100);
        List.Columns.Add("协议", 80);

        var bottom = new Panel { Dock = DockStyle.Bottom, Height = 44, Padding = new Padding(8) };
        var tip = new Label
        {
            Text = "单击选中 / Ctrl·Shift 多选 / 双击直接加速或切换 / 点列头排序（与主列表完全一致）",
            Location = new Point(8, 12), Size = new Size(600, 20),
            ForeColor = Color.Gray, Font = new Font("Microsoft YaHei", 8)
        };
        DeleteButton = new Button { Text = "删除选中节点", Size = new Size(110, 28), Location = new Point(640, 6) };
        CloseButton = new Button { Text = "关闭", Size = new Size(80, 28), Location = new Point(756, 6) };
        CloseButton.Click += (_, _) => Close();
        bottom.Controls.AddRange(new Control[] { tip, DeleteButton, CloseButton });

        Controls.Add(List);
        Controls.Add(bottom);

        // 窗口大小变化时把右下角按钮贴住右边
        void LayoutButtons()
        {
            CloseButton.Left = Math.Max(8, bottom.ClientSize.Width - CloseButton.Width - 8);
            DeleteButton.Left = Math.Max(8, CloseButton.Left - DeleteButton.Width - 8);
        }
        bottom.Resize += (_, _) => LayoutButtons();
        Load += (_, _) => LayoutButtons();
    }
}
