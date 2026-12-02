using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using CannlabTunnel;

class DpiRegression {
  [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr window);
  [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);
  [StructLayout(LayoutKind.Sequential,CharSet=System.Runtime.InteropServices.CharSet.Unicode)] struct NativeFont {
    public int Height, Width, Escapement, Orientation, Weight;
    public byte Italic, Underline, StrikeOut, CharSet, OutPrecision, ClipPrecision, Quality, PitchAndFamily;
    [MarshalAs(UnmanagedType.ByValTStr,SizeConst=32)] public string FaceName;
  }
  [DllImport("gdi32.dll",CharSet=CharSet.Unicode)] static extern int GetObject(IntPtr handle, int size, out NativeFont font);
  static readonly MethodInfo apply = typeof(DpiForm).GetMethod("ApplyDpi", BindingFlags.NonPublic | BindingFlags.Instance);
  static Control Find(Control root, string text) {
    if (root.Text == text) return root;
    foreach(Control c in root.Controls) { Control result = Find(c,text); if(result != null) return result; }
    return null;
  }
  static void Check(bool condition, string message) { if(!condition) throw new Exception(message); }
  static void CheckBorder(Control control) {
    using(var bitmap=new Bitmap(control.Width,control.Height)) {
      control.DrawToBitmap(bitmap,new Rectangle(Point.Empty,bitmap.Size));
      Color top=bitmap.GetPixel(control.Width/2,1), bottom=bitmap.GetPixel(control.Width/2,control.Height-2);
      Color left=bitmap.GetPixel(1,control.Height/2), right=bitmap.GetPixel(control.Width-2,control.Height/2);
      Check(top.ToArgb()==bottom.ToArgb() && left.ToArgb()==right.ToArgb() && top.GetBrightness()<.94F && right.GetBrightness()<.94F,"Incomplete control border: "+control.GetType().Name+" top="+top+" bottom="+bottom+" left="+left+" right="+right);
    }
  }
  static void ValidateText(Control root) {
    using(Graphics g = root.CreateGraphics()) {
      foreach(Control c in root.Controls) {
        if ((c is Button || c is CheckBox || c is Label) && c.Visible && !String.IsNullOrEmpty(c.Text)) {
          float textHeight = c.Font.GetHeight(g);
          Check(c.Height >= textHeight - 2, "Clipped text height: " + c.Text + " control=" + c.Height + " text=" + textHeight);
          if (c is Button) {
            Size needed = TextRenderer.MeasureText(g, c.Text, c.Font, Size.Empty, TextFormatFlags.SingleLine);
            Check(c.Width >= needed.Width + 2, "Clipped button width: " + c.Text);
          }
        }
        if (c is Panel) ValidateText(c);
      }
    }
  }
  [STAThread] static int Main(string[] args) {
    try {
      DpiForm.EnableDpiAwareness(); Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
      using(var backend = new Backend(Path.GetFullPath(args[0]))) {
        Directory.CreateDirectory(backend.Root);
        using(var main = new MainForm(backend,false,true))
        using(var sync = new SyncForm(backend,false))
        using(var npu = new NpuForm(backend,false,34022)) {
          var forms = new[] { (DpiForm)main, sync, npu };
          string[] buttons = {"NPU 终端与映射", "保存设置", "复制 SSH 命令"};
          for(int index=0;index<forms.Length;index++) {
            DpiForm form = forms[index]; IntPtr handle = form.Handle;
            form.Show(); Application.DoEvents();
            Control button = Find(form,buttons[index]); Check(button!=null,"Missing test control");
            apply.Invoke(form,new object[]{96,null}); Rectangle baseline = button.Bounds;
            var results = new Dictionary<int,Rectangle>();
            foreach(int dpi in new[] {96,120,144,192,240,192,144,96,240,96}) {
              apply.Invoke(form,new object[]{dpi,null});
              Check(Math.Abs(button.Width - Math.Round(baseline.Width*dpi/96.0,MidpointRounding.AwayFromZero))<=1,"Wrong control width");
              Check(Math.Abs(button.Height - Math.Round(baseline.Height*dpi/96.0,MidpointRounding.AwayFromZero))<=1,"Wrong control height");
              if(results.ContainsKey(dpi)) Check(results[dpi]==button.Bounds,"Cumulative cross-DPI rounding drift");
              else results[dpi]=button.Bounds;
              Check(form.AutoScaleMode==AutoScaleMode.None && form.MaximumSize.IsEmpty,"Competing autoscale or pixel size cap");
            }
            apply.Invoke(form,new object[]{(int)GetDpiForWindow(form.Handle),null});
            var screens = new List<Screen>(Screen.AllScreens);
            screens.AddRange(Screen.AllScreens);
            foreach(Screen screen in screens) {
              form.Location = new Point(screen.WorkingArea.Left + 20, screen.WorkingArea.Top + 20);
              Application.DoEvents();
              int dpi = (int)GetDpiForWindow(form.Handle);
              // Assert actual WM_DPICHANGED handling, without manually applying DPI.
              Check(form.LayoutDpi==dpi,"Monitor DPI not used");
              NativeFont native;
              IntPtr nativeHandle=SendMessage(button.Handle,0x31,IntPtr.Zero,IntPtr.Zero);
              if(nativeHandle==IntPtr.Zero) {
                PropertyInfo cachedFont=typeof(Control).GetProperty("FontHandle",BindingFlags.Instance|BindingFlags.NonPublic);
                if(cachedFont!=null) nativeHandle=(IntPtr)cachedFont.GetValue(button,null);
              }
              Check(nativeHandle!=IntPtr.Zero && GetObject(nativeHandle,Marshal.SizeOf(typeof(NativeFont)),out native)>0,"Cannot inspect actual Windows control font");
              GetObject(nativeHandle,Marshal.SizeOf(typeof(NativeFont)),out native);
              Check(Math.Abs(Math.Abs(native.Height)-9F*dpi/72F)<=1,"Windows control retained a stale font from the other screen: height="+native.Height+" dpi="+dpi);
              var check=Find(form,"登录 Windows 时启动") as DpiCheckBox;
              if(check!=null) Check(check.GlyphPixels==(int)Math.Round(13*dpi/96.0),"Checkbox retained a system-DPI glyph");
              FieldInfo portField=form.GetType().GetField("port",BindingFlags.Instance|BindingFlags.NonPublic);
              var portInput=portField==null?null:portField.GetValue(form) as PortInput;
              if(portInput!=null) {
                var editor=portInput.Controls[0];
                Check(editor.Top>=0 && editor.Bottom<=portInput.Height,"Port edit was clipped by its border");
                Check(portInput.Value==34022 || portInput.Value==34023,"Port value changed during DPI recreation");
                CheckBorder(portInput);
              }
              CheckBorder(button);
              var combo=Find(form,"云环境") as DpiComboBox;
              Check(Math.Abs(button.Width - Math.Round(baseline.Width*dpi/96.0,MidpointRounding.AwayFromZero))<=1,"Mixed-DPI control width");
              Size expected = index==0 ? new Size(620,670) : index==1 ? new Size(704,516) : new Size(640,338);
              if(!form.AutoScroll) {
                Check(form.ClientSize.Width==(int)Math.Round(expected.Width*dpi/96.0),"Client width did not reconcile after monitor transition");
                Check(form.ClientSize.Height==(int)Math.Round(expected.Height*dpi/96.0),"Client height did not reconcile after monitor transition");
              }
              // CreateGraphics uses the window's actual monitor DPI, not simulated DPI.
              ValidateText(form);
              Console.WriteLine(form.GetType().Name+" monitor="+screen.DeviceName+" primary="+screen.Primary+" bounds="+screen.Bounds+" dpi="+dpi+" client="+form.ClientSize);
            }
            Console.WriteLine("PASS "+form.GetType().Name+" 100/125/150/200/250 percent, round trips, monitor text metrics");
            form.Hide();
          }
        }
      }
      return 0;
    } catch(Exception e) { Console.Error.WriteLine(e.ToString()); return 1; }
  }
}
