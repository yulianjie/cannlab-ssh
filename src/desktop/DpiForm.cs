using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace CannlabTunnel {
  // Every programmatic layout is expressed in 96-DPI units. Rebuild from that
  // immutable baseline, rather than accumulating rounded Scale() operations.
  public class DpiForm : Form {
    sealed class Item {
      public Control Control;
      public Rectangle Bounds;
      public Padding Padding, Margin;
      public Font Font;
      public int RowHeight, HeaderHeight, RowHeaderWidth;
    }
    readonly List<Item> items = new List<Item>();
    Size designClient;
    Font designFont;
    bool complete, applying;
    int layoutDpi = 96;
    public int LayoutDpi { get { return layoutDpi; } }
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr context);
    [DllImport("shcore.dll")] static extern int SetProcessDpiAwareness(int value);
    [StructLayout(LayoutKind.Sequential)] struct NativeRect { public int Left, Top, Right, Bottom; }
    public static void EnableDpiAwareness() {
      try { if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return; } catch (EntryPointNotFoundException) { }
      try { SetProcessDpiAwareness(2); } catch (DllNotFoundException) { } catch (EntryPointNotFoundException) { }
    }
    public DpiForm() { AutoScaleMode = AutoScaleMode.None; }
    protected internal void CompleteDpiLayout() {
      if (complete) return;
      AutoScaleMode = AutoScaleMode.None;
      MinimumSize = MaximumSize = Size.Empty;
      designClient = ClientSize; designFont = (Font)Font.Clone();
      CaptureLayout(Controls); complete = true;
      if (IsHandleCreated) ApplyDpi(CurrentDpi(), null);
    }
    void CaptureLayout(Control.ControlCollection controls) {
      foreach (Control c in controls) {
        var grid = c as DataGridView;
        items.Add(new Item { Control = c, Bounds = c.Bounds, Font = (Font)c.Font.Clone(), Padding = c.Padding, Margin = c.Margin,
          RowHeight = grid == null ? 0 : grid.RowTemplate.Height, HeaderHeight = grid == null ? 0 : grid.ColumnHeadersHeight,
          RowHeaderWidth = grid == null ? 0 : grid.RowHeadersWidth });
        // WinForms manages the native/editor subcontrols of these controls.
        if (!(c is NumericUpDown) && !(c is PortInput) && !(c is ComboBox) && grid == null) CaptureLayout(c.Controls);
      }
    }
    int CurrentDpi() {
      try { uint dpi = GetDpiForWindow(Handle); if (dpi >= 96 && dpi <= 768) return (int)dpi; } catch (EntryPointNotFoundException) { }
      using (Graphics graphics = CreateGraphics()) return Math.Max(96, (int)Math.Round(graphics.DpiX));
    }
    static int Scaled(int value, int dpi) { return (int)Math.Round(value * dpi / 96.0, MidpointRounding.AwayFromZero); }
    static Padding Scaled(Padding p, int dpi) { return new Padding(Scaled(p.Left, dpi), Scaled(p.Top, dpi), Scaled(p.Right, dpi), Scaled(p.Bottom, dpi)); }
    static void SetFont(Control control, Font baseline, int dpi) {
      // Point-sized Font objects retain a system-DPI HFONT in .NET Framework.
      // Their point size stays equal after a monitor move, so merely reusing
      // the Font leaves native text at the old pixel height. Pixel fonts make
      // the monitor-specific size explicit and invalidate the native cache.
      float pixels = baseline.SizeInPoints * dpi / 72F;
      Font current = control.Font;
      if (current.Unit == GraphicsUnit.Pixel && current.FontFamily.Name == baseline.FontFamily.Name &&
          Math.Abs(current.Size - pixels) < .01 && current.Style == baseline.Style) return;
      control.Font = new Font(baseline.FontFamily, pixels, baseline.Style, GraphicsUnit.Pixel, baseline.GdiCharSet);
    }
    void ApplyDpi(int dpi, Rectangle? suggested) {
      if (!complete || applying || IsDisposed || dpi < 96 || dpi > 768) return;
      applying = true;
      SuspendLayout();
      foreach (Item item in items) item.Control.SuspendLayout();
      try {
        layoutDpi = dpi;
        AutoScrollPosition = Point.Empty;
        MinimumSize = MaximumSize = Size.Empty;
        SetFont(this, designFont, dpi);
        foreach (Item item in items) {
          Control control = item.Control;
          if (control.IsDisposed) continue;
          SetFont(control, item.Font, dpi);
          control.Margin = Scaled(item.Margin, dpi); control.Padding = Scaled(item.Padding, dpi);
          control.SetBounds(Scaled(item.Bounds.X, dpi), Scaled(item.Bounds.Y, dpi), Scaled(item.Bounds.Width, dpi), Scaled(item.Bounds.Height, dpi));
          var check = control as DpiCheckBox;
          if(check!=null) check.SetLayoutDpi(dpi);
          var combo = control as DpiComboBox;
          if(combo!=null) combo.SetLayoutDpi(dpi);
          var grid = control as DataGridView;
          if (grid != null) {
            int height = Scaled(item.RowHeight, dpi);
            grid.RowTemplate.Height = height;
            foreach (DataGridViewRow row in grid.Rows) row.Height = height;
            grid.ColumnHeadersHeight = Scaled(item.HeaderHeight, dpi); grid.RowHeadersWidth = Scaled(item.RowHeaderWidth, dpi);
          }
        }
        Rectangle area = suggested.HasValue ? Screen.FromRectangle(suggested.Value).WorkingArea : Screen.FromHandle(Handle).WorkingArea;
        Size full = new Size(Scaled(designClient.Width, dpi), Scaled(designClient.Height, dpi));
        Size frame = Size - ClientSize;
        Size client = new Size(Math.Min(full.Width, Math.Max(300, area.Width - frame.Width)), Math.Min(full.Height, Math.Max(240, area.Height - frame.Height)));
        AutoScroll = client.Width < full.Width || client.Height < full.Height;
        AutoScrollMinSize = AutoScroll ? full : Size.Empty;
        ClientSize = client;
        if (WindowState == FormWindowState.Normal) {
          Point point = suggested.HasValue ? suggested.Value.Location : Location;
          Location = new Point(Math.Max(area.Left, Math.Min(point.X, area.Right - Width)), Math.Max(area.Top, Math.Min(point.Y, area.Bottom - Height)));
        }
        Invalidate(true);
      } finally {
        foreach (Item item in items) if (!item.Control.IsDisposed) item.Control.ResumeLayout(false);
        ResumeLayout(true); applying = false;
      }
    }
    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); if (complete) ApplyDpi(CurrentDpi(), null); }
    protected override void WndProc(ref Message message) {
      if (message.Msg == 0x02E0 && complete) {
        int dpi = (int)(message.WParam.ToInt64() & 0xffff);
        NativeRect rect = (NativeRect)Marshal.PtrToStructure(message.LParam, typeof(NativeRect));
        base.WndProc(ref message);
        ApplyDpi(dpi, Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom));
        // Native non-client (title bar/border) metrics settle after WM_DPICHANGED.
        // Reconcile the client area once more using those new metrics.
        if (IsHandleCreated && !IsDisposed) BeginInvoke(new Action(() => {
          if (!IsDisposed && IsHandleCreated && CurrentDpi() == dpi) ApplyDpi(dpi, null);
        }));
        return;
      }
      base.WndProc(ref message);
    }
    protected override void Dispose(bool disposing) {
      if (disposing) { foreach (Item item in items) item.Font.Dispose(); if (designFont != null) designFont.Dispose(); }
      base.Dispose(disposing);
    }
  }
}
