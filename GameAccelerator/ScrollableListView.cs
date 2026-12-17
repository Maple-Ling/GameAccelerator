using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace GameAccelerator;

/// <summary>
/// 支持「按住左键拖动框选、不松手时滚轮/拖到边缘都能滚动」的 ListView。
///
/// 为什么必须自己实现框选：WinForms ListView 一旦进入原生拖选状态，
/// 内部会锁定视图，LVM_SCROLL / WM_VSCROLL 全部被忽略，滚轮也无效。
///
/// 两个关键点：
/// 1) 框选起点必须锚定在“内容”上（而不是屏幕坐标），否则滚动后框选范围会错位；
///    这里用第一项的 Bounds.Top 作为内容基准，换算成相对偏移。
/// 2) 鼠标拖到列表上/下边缘时用定时器自动滚动（原生有此行为，自定义后需补上）。
/// </summary>
public class ScrollableListView : ListView
{
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_PAINT = 0x000F;
    private const int LVM_SCROLL = 0x1014;
    private const int LVM_GETTOPINDEX = 0x1027;
    private const int WM_VSCROLL = 0x0115;
    private const int SB_LINEUP = 0;
    private const int SB_LINEDOWN = 1;
    private const int RowHeight = 23;
    private const int DragThreshold = 3;
    private const int EdgeZone = 18;        // 距上/下边缘多少像素触发自动滚动

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private bool _down;
    private bool _dragging;
    private Point _start;              // 按下时的 client 坐标
    private Point _current;            // 当前鼠标 client 坐标
    private int _startContentOffset;   // 起点相对“内容顶部”的偏移（滚动后仍指向同一内容点）
    private bool _ctrlOnDown;
    private Rectangle _dragRect = Rectangle.Empty;

    private int _edgeDir;              // -1 向上 / 1 向下 / 0 不动
    private System.Windows.Forms.Timer? _edgeTimer;

    public ScrollableListView()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
        DoubleBuffered = true;
    }

    private static Point LParamPoint(IntPtr l) =>
        new((short)((long)l & 0xFFFF), (short)(((long)l >> 16) & 0xFFFF));

    private int HeaderHeight() => Items.Count > 0 ? Math.Max(18, Items[0].Bounds.Top) : 25;

    /// <summary>当前“内容顶部”对应的 client Y（随滚动变化，用于把起点锚定到内容）</summary>
    private int ContentTop() => Items.Count > 0 ? Items[0].Bounds.Top : HeaderHeight();

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case WM_LBUTTONDOWN:
            {
                var p = LParamPoint(m.LParam);
                if (p.Y < HeaderHeight()) { base.WndProc(ref m); return; }   // 列头排序交给原生
                BeginDrag(p);
                return;
            }
            case WM_LBUTTONDBLCLK:
            {
                var p = LParamPoint(m.LParam);
                if (p.Y < HeaderHeight()) { base.WndProc(ref m); return; }
                BeginDrag(p);
                OnDoubleClick(EventArgs.Empty);      // 双击加速靠这个事件
                return;
            }
            case WM_MOUSEMOVE:
            {
                if (_down) { MoveDrag(LParamPoint(m.LParam)); return; }
                break;
            }
            case WM_LBUTTONUP:
            {
                if (_down) { EndDrag(); return; }
                break;
            }
            case WM_MOUSEWHEEL:
            {
                if (_dragging)
                {
                    ScrollByWheel((short)((long)m.WParam >> 16));
                    ApplySelection();        // 起点锚定内容，滚动后自动跟随
                    Invalidate();
                    return;
                }
                base.WndProc(ref m);         // 非拖动：原生滚动
                return;
            }
        }

        base.WndProc(ref m);

        // 在控件自身绘制里补画选择框（随重绘刷新，不会残留）
        if (m.Msg == WM_PAINT && _dragging && _dragRect.Width > 0 && _dragRect.Height > 0)
        {
            using var g = Graphics.FromHwnd(Handle);
            using var pen = new Pen(Color.FromArgb(0, 120, 215)) { DashStyle = DashStyle.Dash };
            g.DrawRectangle(pen, _dragRect);
        }
    }

    private void BeginDrag(Point p)
    {
        Focus();
        _down = true;
        _dragging = false;
        _dragRect = Rectangle.Empty;
        _start = _current = p;
        _startContentOffset = p.Y - ContentTop();   // 锚定到内容
        _ctrlOnDown = (ModifierKeys & Keys.Control) != 0;

        var hit = GetItemAt(p.X, p.Y);
        if (hit != null)
        {
            if (!_ctrlOnDown) SelectedItems.Clear();
            hit.Selected = true;
        }
        else if (!_ctrlOnDown)
        {
            SelectedItems.Clear();
        }

        Capture = true;
    }

    private void MoveDrag(Point p)
    {
        _current = p;
        if (!_dragging && (Math.Abs(p.X - _start.X) >= DragThreshold || Math.Abs(p.Y - _start.Y) >= DragThreshold))
            _dragging = true;

        if (_dragging)
        {
            UpdateEdge(p);
            _dragRect = DragRect();
            Invalidate();
            ApplySelection();
        }
    }

    private void EndDrag()
    {
        _down = false;
        _dragging = false;
        _dragRect = Rectangle.Empty;
        Capture = false;
        StopEdgeScroll();
        Invalidate();
    }

    // ---------- 拖到边缘自动滚动 ----------

    private void UpdateEdge(Point p)
    {
        int top = HeaderHeight() + EdgeZone;
        int bottom = ClientSize.Height - EdgeZone;
        _edgeDir = p.Y < top ? -1 : (p.Y > bottom ? 1 : 0);

        if (_edgeDir == 0) StopEdgeScroll();
        else StartEdgeScroll();
    }

    private void StartEdgeScroll()
    {
        if (_edgeTimer != null) return;
        _edgeTimer = new System.Windows.Forms.Timer { Interval = 60 };
        _edgeTimer.Tick += EdgeScrollTick;
        _edgeTimer.Start();
    }

    private void StopEdgeScroll()
    {
        _edgeDir = 0;
        if (_edgeTimer != null)
        {
            _edgeTimer.Stop();
            _edgeTimer.Tick -= EdgeScrollTick;
            _edgeTimer.Dispose();
            _edgeTimer = null;
        }
    }

    private void EdgeScrollTick(object? sender, EventArgs e)
    {
        if (!_dragging || _edgeDir == 0) return;
        ScrollByPixels(_edgeDir * 12);      // 每 60ms 滚 12px（约 200px/s）
        ApplySelection();
        Invalidate();
    }

    // ---------- 几何与选择 ----------

    private Rectangle DragRect()
    {
        int startY = ContentTop() + _startContentOffset;   // 起点跟随内容
        int x1 = Math.Min(_start.X, _current.X);
        int x2 = Math.Max(_start.X, _current.X);
        int y1 = Math.Min(startY, _current.Y);
        int y2 = Math.Max(startY, _current.Y);
        return Rectangle.FromLTRB(x1, y1, x2, y2);
    }

    private void ApplySelection()
    {
        var r = DragRect();
        BeginUpdate();
        try
        {
            if (!_ctrlOnDown) SelectedItems.Clear();
            for (int i = 0; i < Items.Count; i++)
                if (Items[i].Bounds.IntersectsWith(r))
                    Items[i].Selected = true;
        }
        finally { EndUpdate(); }
    }

    // ---------- 滚动 ----------

    private int TopIndex() => (int)SendMessage(Handle, LVM_GETTOPINDEX, IntPtr.Zero, IntPtr.Zero);

    private void ScrollByPixels(int dy)
    {
        if (dy == 0 || !IsHandleCreated || IsDisposed) return;
        var before = TopIndex();
        SendMessage(Handle, LVM_SCROLL, IntPtr.Zero, (IntPtr)dy);
        if (TopIndex() == before)
            SendMessage(Handle, WM_VSCROLL, (IntPtr)(dy > 0 ? SB_LINEDOWN : SB_LINEUP), IntPtr.Zero);
    }

    /// <summary>按滚轮增量（±120 的倍数）滚动列表</summary>
    public void ScrollByWheel(int delta)
    {
        if (!IsHandleCreated || IsDisposed) return;

        var lines = SystemInformation.MouseWheelScrollLines;
        if (lines <= 0) lines = 3;
        var notches = Math.Max(1, Math.Abs(delta) / 120);
        var dir = delta > 0 ? -1 : 1;
        ScrollByPixels(dir * notches * lines * RowHeight);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) StopEdgeScroll();
        base.Dispose(disposing);
    }
}
