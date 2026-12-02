using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Windows.Forms;

namespace CannlabTunnel {
  // Avoid the .NET Framework themed CheckBox glyph cache (system DPI rather
  // than the current monitor DPI). Keep the normal CheckBox input/UIA model.
  public sealed class DpiCheckBox : CheckBox {
    int dpi = 96;
    public DpiCheckBox() {
      SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
    }
    internal void SetLayoutDpi(int value) { dpi = value; Invalidate(); }
    public int GlyphPixels { get { return Math.Max(13, (int)Math.Round(13 * dpi / 96.0)); } }
    protected override void OnPaint(PaintEventArgs e) {
      e.Graphics.ResetTransform(); e.Graphics.PageUnit=GraphicsUnit.Pixel; e.Graphics.PageScale=1;
      e.Graphics.Clear(BackColor);
      int size = GlyphPixels, gap = Math.Max(5, (int)Math.Round(5 * dpi / 96.0));
      var box = new Rectangle(1, Math.Max(1, (Height-size)/2), size-2, size-2);
      using(var fill = new SolidBrush(Checked ? (Enabled ? Color.FromArgb(100,78,223) : SystemColors.GrayText) : Color.White)) e.Graphics.FillRectangle(fill, box);
      using(var pen = new Pen(Checked ? Color.FromArgb(100,78,223) : Color.FromArgb(150,160,180), Math.Max(1F,dpi/96F))) e.Graphics.DrawRectangle(pen,box);
      if(Checked) {
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using(var pen = new Pen(Color.White,Math.Max(1.5F,1.5F*dpi/96F))) {
          pen.StartCap=pen.EndCap=LineCap.Round;
          e.Graphics.DrawLines(pen,new[] {new PointF(size*.22F,box.Top+size*.52F),new PointF(size*.43F,box.Top+size*.73F),new PointF(size*.80F,box.Top+size*.27F)});
        }
      }
      var text = new Rectangle(size+gap,0,Math.Max(0,Width-size-gap),Height);
      TextRenderer.DrawText(e.Graphics,Text,Font,text,Enabled ? ForeColor : SystemColors.GrayText,
        TextFormatFlags.Left|TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.EndEllipsis|TextFormatFlags.NoPadding);
      if(Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(e.Graphics,text);
    }
    protected override void OnCheckedChanged(EventArgs e) { base.OnCheckedChanged(e); Invalidate(); }
    protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }
    protected override void OnMouseEnter(EventArgs e) { base.OnMouseEnter(e); Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); Invalidate(); }
  }

  // A complete, DPI-stable input border instead of NumericUpDown's cached
  // native edit/spinner non-client metrics. Port entry keeps numeric bounds.
  public sealed class PortInput : UserControl {
    readonly TextBox edit = new TextBox { BorderStyle=BorderStyle.None, Text="34022" };
    public decimal Minimum { get; set; }
    public decimal Maximum { get; set; }
    public decimal Value {
      get {
        decimal value;
        if(!Decimal.TryParse(edit.Text,NumberStyles.None,CultureInfo.InvariantCulture,out value) || value<Minimum || value>Maximum)
          throw new ArgumentException("端口必须是 "+Minimum+"–"+Maximum+" 的整数。");
        return value;
      }
      set {
        if(value<Minimum || value>Maximum || Decimal.Truncate(value)!=value) throw new ArgumentOutOfRangeException("value");
        edit.Text=value.ToString(CultureInfo.InvariantCulture);
      }
    }
    public PortInput() {
      Minimum=1024; Maximum=65535; BackColor=Color.White;
      SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw,true);
      Controls.Add(edit); TabStop=false;
      edit.KeyPress += (sender,e) => { if(!Char.IsControl(e.KeyChar) && (e.KeyChar<'0'||e.KeyChar>'9')) e.Handled=true; };
      edit.Enter += (sender,e) => Invalidate(); edit.Leave += (sender,e) => Invalidate();
    }
    protected override void OnFontChanged(EventArgs e) { base.OnFontChanged(e); if(edit!=null){edit.Font=Font; Fit();} }
    protected override void OnResize(EventArgs e) { base.OnResize(e); Fit(); }
    protected override void OnEnabledChanged(EventArgs e) { base.OnEnabledChanged(e); Invalidate(); }
    void Fit() {
      if(edit==null) return;
      int gap=Math.Max(3,(int)Math.Round(Font.Size*0.30));
      edit.SetBounds(gap,Math.Max(1,(Height-edit.PreferredHeight)/2),Math.Max(1,Width-gap*2),edit.PreferredHeight);
    }
    protected override void OnPaint(PaintEventArgs e) {
      e.Graphics.ResetTransform(); e.Graphics.PageUnit=GraphicsUnit.Pixel; e.Graphics.PageScale=1;
      base.OnPaint(e);
      using(var pen=new Pen(edit.Focused?Color.FromArgb(100,78,223):Color.FromArgb(180,190,208),Math.Max(1F,Font.Size/12F))) e.Graphics.DrawRectangle(pen,1,1,Width-3,Height-3);
    }
  }

  public sealed class DpiComboBox : ComboBox {
    int layoutDpi;
    public DpiComboBox() {
      FlatStyle=FlatStyle.Flat;
      DrawMode=DrawMode.OwnerDrawFixed;
      SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw,true);
    }
    protected override void OnPaint(PaintEventArgs e) {
      e.Graphics.ResetTransform(); e.Graphics.PageUnit=GraphicsUnit.Pixel; e.Graphics.PageScale=1;
      e.Graphics.Clear(Enabled?Color.White:SystemColors.Control);
      using(var pen=new Pen(Color.FromArgb(180,190,208),Math.Max(1F,layoutDpi/96F))) e.Graphics.DrawRectangle(pen,1,1,Width-3,Height-3);
      int arrow=Math.Max(6,(int)Math.Round(6*Math.Max(96,layoutDpi)/96.0));
      int right=Width-arrow*2, middle=Height/2;
      using(var pen=new Pen(Enabled?Color.FromArgb(90,100,120):SystemColors.GrayText,Math.Max(1F,layoutDpi/96F)))
        e.Graphics.DrawLines(pen,new[]{new Point(right-arrow/2,middle-arrow/4),new Point(right,middle+arrow/4),new Point(right+arrow/2,middle-arrow/4)});
      string value=SelectedItem==null?Text:GetItemText(SelectedItem);
      TextRenderer.DrawText(e.Graphics,value,Font,new Rectangle(5,1,Math.Max(0,right-arrow-6),Height-2),Enabled?ForeColor:SystemColors.GrayText,
        TextFormatFlags.Left|TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.EndEllipsis|TextFormatFlags.NoPadding);
    }
    protected override void OnDrawItem(DrawItemEventArgs e) {
      e.DrawBackground();
      if(e.Index>=0) TextRenderer.DrawText(e.Graphics,GetItemText(Items[e.Index]),Font,e.Bounds,e.ForeColor,
        TextFormatFlags.Left|TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine);
      e.DrawFocusRectangle();
    }
    protected override void OnSelectedIndexChanged(EventArgs e) { base.OnSelectedIndexChanged(e); Invalidate(); }
    internal void SetLayoutDpi(int dpi) {
      if(layoutDpi==dpi) return;
      layoutDpi=dpi;
      ItemHeight=Math.Max(16,(int)Math.Round(22*dpi/96.0));
      // Rebuild the native dropdown/editor at the destination monitor DPI.
      // The managed collection, selection and event handlers remain intact.
      if(IsHandleCreated && !DroppedDown) RecreateHandle();
      Invalidate();
    }
  }
  public sealed class DpiButton : Button {
    public DpiButton() { SetStyle(ControlStyles.UserPaint|ControlStyles.AllPaintingInWmPaint|ControlStyles.OptimizedDoubleBuffer|ControlStyles.ResizeRedraw,true); }
    protected override void OnPaint(PaintEventArgs e) {
      e.Graphics.ResetTransform(); e.Graphics.PageUnit=GraphicsUnit.Pixel; e.Graphics.PageScale=1;
      Color fill=Enabled?BackColor:Color.FromArgb(247,248,251);
      e.Graphics.Clear(fill);
      Color border=FlatAppearance.BorderColor;
      if(border.IsEmpty || border==SystemColors.ControlDark) border=Color.FromArgb(205,212,226);
      using(var pen=new Pen(border,Math.Max(1F,Font.Size/12F))) e.Graphics.DrawRectangle(pen,1,1,Width-3,Height-3);
      TextRenderer.DrawText(e.Graphics,Text,Font,new Rectangle(3,2,Width-6,Height-4),Enabled?ForeColor:SystemColors.GrayText,
        TextFormatFlags.HorizontalCenter|TextFormatFlags.VerticalCenter|TextFormatFlags.SingleLine|TextFormatFlags.EndEllipsis|TextFormatFlags.NoPadding);
      if(Focused && ShowFocusCues) ControlPaint.DrawFocusRectangle(e.Graphics,new Rectangle(4,4,Width-8,Height-8));
    }
  }
}
