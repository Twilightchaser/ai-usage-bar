// SPDX-License-Identifier: GPL-3.0-or-later
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace AIUsageBar
{
    public class WindowMetric
    {
        public string label { get; set; }
        public double pct { get; set; }
        public bool hasPct { get; set; }
        public int used { get; set; }
        public int limit { get; set; }
        public long resetAt { get; set; }
        public long windowMs { get; set; }
    }

    public class ProviderSnapshot
    {
        public string provider { get; set; }
        public string tier { get; set; }
        public string mode { get; set; }
        public string account { get; set; }
        public string statusText { get; set; }
        public long updatedAt { get; set; }
        public WindowMetric session { get; set; }
        public WindowMetric weekly { get; set; }
    }

    public class AppState
    {
        public double left { get; set; }
        public double top { get; set; }
        public bool hasPos { get; set; }
        public bool topmost { get; set; }
        public string dockEdge { get; set; }
        public ProviderSnapshot gemini { get; set; }
        public ProviderSnapshot chatgpt { get; set; }
    }

    public class UsageBarWindow : Window
    {
        private const int ListenPort = 27182;
        private readonly string _statePath;
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();
        private readonly object _stateLock = new object();

        private AppState _state;
        private TcpListener _listenerV4;
        private TcpListener _listenerV6;
        private Thread _serverThreadV4;
        private Thread _serverThreadV6;
        private volatile bool _running = true;

        private DispatcherTimer _tickTimer;
        private Forms.NotifyIcon _trayIcon;
        private Forms.ToolStripMenuItem _topmostMenuItem;
        


        private sealed class MetricView
        {
            public TextBlock Percent, Reset;
            public Border Track, Fill;
        }
        private MetricView _gem5, _gem7, _gpt5, _gpt7;
        private Button _pinBtn;
        private TextBlock _bridgeStatusText;
        private Ellipse _bridgeStatusDot;


        // Edge tab is a genuinely small window rather than an oversized
        // window pushed onto a neighboring monitor.
        private const double FullWidth = 630, TabDepth = 20, TabLength = 76, SnapDistance = 34;
        private FrameworkElement _fullContent;
        private double _fullHeight = 190;
        private Rect _dockArea, _fullRect;
        private string _edge = "";
        private bool _collapsed, _dragging, _motionReady;

        private bool _animating, _previewMode;
        private DispatcherTimer _motionTimer;
        private DispatcherTimer _auroraTimer;
        private System.Diagnostics.Stopwatch _motionClock;
        private Canvas _motionCanvas;
        private FrameworkElement _motionTab;
        private Rect _motionStart,_motionEnd,_tabRect;
        private bool _motionOpening;
        private const double MotionMs=245;
        private System.Windows.Media.Imaging.WriteableBitmap _auroraBitmap;
        private const int AuroraW=315,AuroraH=94;
        private readonly int[] _auroraPixels=new int[AuroraW*AuroraH];
        private readonly System.Diagnostics.Stopwatch _auroraClock=System.Diagnostics.Stopwatch.StartNew();

        private static double MotionEase(double t)
        {
            t=Math.Max(0,Math.Min(1,t));
            return 1-Math.Pow(1-t,3);
        }
        private static Rect BlendRect(Rect a,Rect b,double t)
        {
            return new Rect(a.X+(b.X-a.X)*t,a.Y+(b.Y-a.Y)*t,
                            a.Width+(b.Width-a.Width)*t,a.Height+(b.Height-a.Height)*t);
        }

        // A clipped, full-size panel is revealed from the edge tab; UI text
        // never stretches or reflows during the sliding transition.
        private void BeginDockMotion(bool opening)
        {
            if(_animating) return;
            _animating=true; _motionOpening=opening;
            _tabRect=TabAtEdge(_dockArea,_fullRect,_edge);
            _motionStart=opening?_tabRect:_fullRect;
            _motionEnd=opening?_fullRect:_tabRect;
            Content=null;
            _motionCanvas=new Canvas{ClipToBounds=true,IsHitTestVisible=false};
            _fullContent.Width=Math.Max(1,_fullRect.Width-_fullContent.Margin.Left-_fullContent.Margin.Right); _fullContent.Height=Math.Max(1,_fullRect.Height-_fullContent.Margin.Top-_fullContent.Margin.Bottom);
            _motionCanvas.Children.Add(_fullContent);
            _motionTab=BuildTab(_edge);
            _motionTab.Width=_tabRect.Width; _motionTab.Height=_tabRect.Height;
            _motionCanvas.Children.Add(_motionTab);
            Content=_motionCanvas;
            ApplyMotionFrame(0);
            _motionClock=System.Diagnostics.Stopwatch.StartNew();
            _motionTimer=new DispatcherTimer(DispatcherPriority.Render){Interval=TimeSpan.FromMilliseconds(16)};
            _motionTimer.Tick += delegate {
                double t=Math.Min(1,_motionClock.Elapsed.TotalMilliseconds/MotionMs);
                ApplyMotionFrame(t);
                if(t>=1) FinishDockMotion();
            };
            _motionTimer.Start();
        }
        private void ApplyMotionFrame(double t)
        {
            double e=MotionEase(t);
            Rect r=BlendRect(_motionStart,_motionEnd,e);
            MoveTo(r);
            Canvas.SetLeft(_fullContent,_fullRect.Left-r.Left);
            Canvas.SetTop(_fullContent,_fullRect.Top-r.Top);
            Canvas.SetLeft(_motionTab,_tabRect.Left-r.Left);
            Canvas.SetTop(_motionTab,_tabRect.Top-r.Top);
            double visible=_motionOpening?e:1-e;
            _fullContent.Opacity=Math.Min(1,visible*1.5);
            _motionTab.Opacity=Math.Max(0,1-visible*2.4);
        }
        private void FinishDockMotion()
        {
            if(!_animating)return;
            if(_motionTimer!=null)_motionTimer.Stop();
            Content=null;
            _motionCanvas.Children.Clear();
            _fullContent.Opacity=1;_fullContent.Width=double.NaN;_fullContent.Height=double.NaN;
            _collapsed=!_motionOpening;_animating=false;
            _hoverSince=DateTime.MinValue;_leaveSince=DateTime.UtcNow;
            Content=_collapsed?(FrameworkElement)BuildTab(_edge):_fullContent;
            MoveTo(_collapsed?_tabRect:_fullRect);
            if(!_collapsed){UpdateLayout();RefreshUI();}
            SavePosition();
        }

        // Adapted from the user's startup animation's flowing-wave and
        // aurora modes. Render at compact native resolution; no external
        // assets or network calls, no updates while the bar is hidden.
        private void PaintAurora(double t)
        {
            if(_auroraBitmap==null)return;
            double time=t*.42;
            for(int j=0;j<AuroraH;j++)
            {
                double y=(j/(double)(AuroraH-1)-.5)*1.7;
                for(int i=0;i<AuroraW;i++)
                {
                    double x=i/(double)(AuroraW-1);
                    double u=x*2-1;
                    double wave=y-.27*Math.Sin(5*u+time)-.12*Math.Cos(10*u-time*.7);
                    double line=.5+.5*Math.Cos(92*wave+3*Math.Sin(u*4+time));
                    double ribbon=(.28+.72*line*line*line*line)*Math.Exp(-7.5*wave*wave);
                    double bloomA=Math.Exp(-2.9*(u+.62-.16*Math.Sin(time*.55))*(u+.62-.16*Math.Sin(time*.55))-3.5*(y+.20)*(y+.20));
                    double bloomB=Math.Exp(-3.6*(u-.61)*(u-.61)-3.0*(y-.23*Math.Cos(time*.7))*(y-.23*Math.Cos(time*.7)));
                    double a=.46*bloomA+ribbon*(1-x)*.65;
                    double b=.48*bloomB+ribbon*x*.65;
                    int grain=((i*2731+j*13171+i*j*19)^((i+j)*719))&3;
                    int r=Math.Min(255,12+grain+(int)(67*a+13*b));
                    int g=Math.Min(255,14+grain+(int)(62*a+103*b));
                    int bl=Math.Min(255,22+grain+(int)(135*a+92*b));
                    _auroraPixels[j*AuroraW+i]=unchecked((int)0xff000000)|(r<<16)|(g<<8)|bl;
                }
            }
            _auroraBitmap.WritePixels(new Int32Rect(0,0,AuroraW,AuroraH),_auroraPixels,AuroraW*4,0);
        }

        private ImageBrush AuroraBrush()
        {
            _auroraBitmap=new System.Windows.Media.Imaging.WriteableBitmap(AuroraW,AuroraH,96,96,PixelFormats.Bgra32,null);
            PaintAurora(2.1);
            return new ImageBrush(_auroraBitmap){Stretch=Stretch.Fill};
        }
        private void StartAurora()
        {
            if(_auroraTimer!=null)return;
            _auroraTimer=new DispatcherTimer(DispatcherPriority.Background){Interval=TimeSpan.FromMilliseconds(42)};
            _auroraTimer.Tick+=delegate{
                if(IsVisible&&(!_collapsed||_animating))PaintAurora(_auroraClock.Elapsed.TotalSeconds);
            };
            _auroraTimer.Start();
        }

        private DispatcherTimer _dockTimer;
        private DateTime _hoverSince = DateTime.MinValue, _leaveSince = DateTime.MinValue;

        private Rect ScreenArea(Forms.Screen screen)
        {
            var a = screen.WorkingArea;
            var source = PresentationSource.FromVisual(this);
            Matrix scale = source != null && source.CompositionTarget != null ?
                source.CompositionTarget.TransformFromDevice : Matrix.Identity;
            System.Windows.Point tl = scale.Transform(new System.Windows.Point(a.Left, a.Top));
            System.Windows.Point br = scale.Transform(new System.Windows.Point(a.Right, a.Bottom));
            return new Rect(tl, br);
        }

        private Forms.Screen ScreenAtWindow()
        {
            var source = PresentationSource.FromVisual(this);
            Matrix scale = source != null && source.CompositionTarget != null ?
                source.CompositionTarget.TransformToDevice : Matrix.Identity;
            var p = scale.Transform(new System.Windows.Point(Left + Math.Max(1, Width)/2, Top + Math.Max(1, ActualHeight)/2));
            return Forms.Screen.FromPoint(new System.Drawing.Point((int)p.X, (int)p.Y));
        }

        private static double Limit(double n, double low, double high)
        { return Math.Max(low, Math.Min(n, Math.Max(low, high))); }

        private static string NearestEdge(Rect window, Rect area)
        {
            double[] d = {window.Left-area.Left, area.Right-window.Right, window.Top-area.Top, area.Bottom-window.Bottom};
            string[] names = {"left","right","top","bottom"};
            int best = 0;
            for (int i=1;i<4;i++) if (d[i] < d[best]) best=i;
            return d[best] <= SnapDistance ? names[best] : "";
        }

        private static Rect FullAtEdge(Rect area, Rect w, string edge)
        {
            double x=Limit(w.Left, area.Left, area.Right-w.Width);
            double y=Limit(w.Top, area.Top, area.Bottom-w.Height);
            if(edge=="left") x=area.Left;
            else if(edge=="right") x=Math.Max(area.Left,area.Right-w.Width);
            else if(edge=="top") y=area.Top;
            else if(edge=="bottom") y=Math.Max(area.Top,area.Bottom-w.Height);
            return new Rect(x,y,w.Width,w.Height);
        }

        private static Rect TabAtEdge(Rect area, Rect full, string edge)
        {
            if(edge=="left" || edge=="right")
            {
                double x=edge=="left"?area.Left:area.Right-TabDepth;
                double y=Limit(full.Top+(full.Height-TabLength)/2,area.Top,area.Bottom-TabLength);
                return new Rect(x,y,TabDepth,TabLength);
            }
            double tx=Limit(full.Left+(full.Width-TabLength)/2,area.Left,area.Right-TabLength);
            double ty=edge=="top"?area.Top:area.Bottom-TabDepth;
            return new Rect(tx,ty,TabLength,TabDepth);
        }

        private void MoveTo(Rect r)
        {
            SizeToContent = SizeToContent.Manual;
            Width = r.Width; Height = r.Height;
            Left = r.Left; Top = r.Top;
        }

        private void InitDocking()
        {
            if (_dockTimer != null) return;
            _fullContent = (FrameworkElement)Content;
            _fullHeight = ActualHeight > 60 ? ActualHeight : 190;
            _dockTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
            _dockTimer.Tick += delegate { DockTick(); };
            _dockTimer.Start(); StartAurora();
            Rect area = ScreenArea(ScreenAtWindow());
            Rect w = new Rect(Left, Top, FullWidth, _fullHeight);
            string initial = _state.dockEdge;
            // First launch of the new version snaps a near-edge placement.
            if (initial == null) initial = NearestEdge(w,area);
            if(initial=="left"||initial=="right"||initial=="top"||initial=="bottom")
            {
                _edge=initial; _dockArea=area; _fullRect=FullAtEdge(area,w,_edge);
                CollapseDock();
            }
            else
            {
                _fullRect=FullAtEdge(area,w,"");
                MoveTo(_fullRect); SavePosition();
            }
            _motionReady=true;
        }

        private void DockTick()
        {
            if(_dragging || _animating || !IsVisible || _edge=="" || _fullContent==null) return;
            DateTime now=DateTime.UtcNow;
            if(_collapsed)
            {
                if(IsMouseOver)
                {
                    if(_hoverSince==DateTime.MinValue) _hoverSince=now;
                    if((now-_hoverSince).TotalMilliseconds>=120) ExpandDock();
                }
                else _hoverSince=DateTime.MinValue;
            }
            else
            {
                if(PointerWithinFull() || Mouse.LeftButton==MouseButtonState.Pressed) _leaveSince=DateTime.MinValue;
                else
                {
                    if(_leaveSince==DateTime.MinValue) _leaveSince=now;
                    if((now-_leaveSince).TotalMilliseconds>=650) CollapseDock();
                }
            }
        }

        private bool PointerWithinFull()
        {
            var source=PresentationSource.FromVisual(this);
            Matrix m=source!=null && source.CompositionTarget!=null?source.CompositionTarget.TransformFromDevice:Matrix.Identity;
            var cursor=Forms.Cursor.Position;
            var point=m.Transform(new System.Windows.Point(cursor.X,cursor.Y));
            return new Rect(Left-2,Top-2,Width+4,Height+4).Contains(point);
        }
        private FrameworkElement BuildTab(string edge)
        {
            bool vertical=edge=="left"||edge=="right";
            Border b = new Border {
                Background=BrushFromHex("#F7191A1F"), BorderBrush=BrushFromHex("#505460"),
                BorderThickness=new Thickness(1), Cursor=Cursors.Hand,
                CornerRadius=edge=="left"?new CornerRadius(0,9,9,0):
                    edge=="right"?new CornerRadius(9,0,0,9):
                    edge=="top"?new CornerRadius(0,0,9,9):new CornerRadius(9,9,0,0),
                ToolTip="悬停展开 · 拖动面板可换边"
            };
            StackPanel dots=new StackPanel { Orientation=vertical?Orientation.Vertical:Orientation.Horizontal,
                HorizontalAlignment=HorizontalAlignment.Center, VerticalAlignment=VerticalAlignment.Center };
            foreach(string color in new[]{"#A8B0FF","#79D9BD"})
            {
                Border mark = new Border { Width=vertical?6:22, Height=vertical?22:6,
                    Background=BrushFromHex(color), CornerRadius=new CornerRadius(3),
                    Margin=vertical?new Thickness(0,2,0,2):new Thickness(2,0,2,0) };
                dots.Children.Add(mark);
            }
            b.Child=dots;
            b.MouseLeftButtonDown += delegate { ExpandDock(); };
            return b;
        }


        private void CollapseDock()
        {
            if(_edge==""||_collapsed||_animating||_fullContent==null) return;
            _fullRect=FullAtEdge(_dockArea,new Rect(Left,Top,FullWidth,_fullHeight),_edge);
            // Initial docking should not flash a big panel.
            if(!_motionReady)
            {
                _collapsed=true; _hoverSince=DateTime.MinValue; _leaveSince=DateTime.MinValue;
                Content=BuildTab(_edge); MoveTo(TabAtEdge(_dockArea,_fullRect,_edge)); SavePosition();
                return;
            }
            BeginDockMotion(false);
        }

        private void ExpandDock()
        {
            if(!_collapsed||_animating) return;
            BeginDockMotion(true);
        }

        private void DragFinished()
        {
            _dockArea=ScreenArea(Forms.Screen.FromPoint(Forms.Cursor.Position));
            Rect w=new Rect(Left,Top,FullWidth,_fullHeight);
            _edge=NearestEdge(w,_dockArea);
            _fullRect=FullAtEdge(_dockArea,w,_edge);
            MoveTo(_fullRect);
            _hoverSince=DateTime.MinValue; _leaveSince=DateTime.UtcNow;
            SavePosition();
        }

        private void ShowExpanded()
        {
            Show(); ExpandDock(); Activate();
            _leaveSince=DateTime.UtcNow;
        }


        public UsageBarWindow(bool preview = false)
        {
            _previewMode=preview;
            string exeDir = AppDomain.CurrentDomain.BaseDirectory;
            _statePath = System.IO.Path.Combine(exeDir, "state.json");
            LoadState();

            Title = "AI Usage Bar";
            WindowStyle = WindowStyle.None;
            AllowsTransparency = true;
            Background = System.Windows.Media.Brushes.Transparent;
            ResizeMode = ResizeMode.NoResize;
            ShowInTaskbar = false;
            Topmost = _state.topmost;
            Width = 630; FontFamily = new System.Windows.Media.FontFamily("Segoe UI");
            SizeToContent = SizeToContent.Height;

            BuildUI();
            if (preview) return;
            RestorePosition();
            Loaded += delegate { InitDocking(); };
            InitTrayIcon();
            StartLocalServer();

            _tickTimer = new DispatcherTimer();
            _tickTimer.Interval = TimeSpan.FromSeconds(1);
            _tickTimer.Tick += delegate { RefreshUI(); };
            _tickTimer.Start();

            RefreshUI();

            Closing += delegate
            {
                SaveState();
            };
        }

        private static SolidColorBrush BrushFromHex(string hex)
        {
            return (SolidColorBrush)(new BrushConverter().ConvertFromString(hex));
        }


        private void BuildUI()
        {
            Border outer = new Border {
                Margin = new Thickness(8), Padding = new Thickness(9),
                CornerRadius = new CornerRadius(21),
                Background = AuroraBrush(),
                BorderBrush = BrushFromHex("#41434C"), BorderThickness = new Thickness(1),
                Effect = new DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Opacity = .5, Color = Colors.Black }
            };
            Grid root = new Grid { Background = System.Windows.Media.Brushes.Transparent };
            outer.Child = root;
            root.MouseLeftButtonDown += Bar_MouseLeftButtonDown;
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(9) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(9) });
            root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(40) });
            Border gem = BuildCard("Gemini", "#A8B0FF", "#C8323155", "#454B78", "#AB1B203A", "https://gemini.google.com/usage", out _gem5, out _gem7);
            root.Children.Add(gem);
            Border gpt = BuildCard("GPT", "#79D9BD", "#C8254941", "#31675A", "#AB172E2E", "https://chatgpt.com/settings/usage?tab=overview", out _gpt5, out _gpt7);
            Grid.SetColumn(gpt, 2); root.Children.Add(gpt);

            StackPanel controls = new StackPanel { VerticalAlignment = VerticalAlignment.Top };
            _pinBtn = MakeButton("\u25C6", "#B6BDC9", "#30323B", "#454954", 40, 40, 18);
            _pinBtn.Click += delegate { ToggleTopmost(); };
            controls.Children.Add(_pinBtn);
            Button hide = MakeButton("\u00D7", "#C6CAD2", "#30323B", "#47414B", 40, 40, 24);
            hide.Margin = new Thickness(0, 8, 0, 0);
            hide.ToolTip = "最小化到系统托盘";
            hide.Click += delegate { Hide(); };
            controls.Children.Add(hide);
            Grid.SetColumn(controls, 4); root.Children.Add(controls);

            // Keep bridge error fields for the existing server; display only via tooltip.
            _bridgeStatusText = new TextBlock();
            _bridgeStatusDot = new Ellipse();
            Content = outer;
            UpdatePinButtonVisual();
        }

        private Border BuildCard(string name, string accent, string buttonBg, string hover, string cardBg, string url, out MetricView session, out MetricView weekly)
        {
            Border card = new Border { CornerRadius = new CornerRadius(14), Padding = new Thickness(10),
                Background = BrushFromHex(cardBg), BorderThickness = new Thickness(1), BorderBrush = BrushFromHex(buttonBg) };
            StackPanel stack = new StackPanel();
            card.Child = stack;
            Button header = MakeButton(name + "  \u2197", accent, buttonBg, hover, double.NaN, 36, 16);
            header.HorizontalAlignment = HorizontalAlignment.Stretch;
            header.HorizontalContentAlignment = HorizontalAlignment.Left;
            header.Padding = new Thickness(11,0,11,0);
            header.ToolTip = "打开 " + name + " 用量页面";
            header.Click += delegate { OpenUrl(url); };
            stack.Children.Add(header);
            session = BuildMetric("5h", accent, stack);
            weekly = BuildMetric("7d", accent, stack);
            return card;
        }

        private MetricView BuildMetric(string label, string accent, StackPanel parent)
        {
            MetricView v = new MetricView();
            Grid g = new Grid { Margin = new Thickness(2, 9, 2, 0) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(33) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(67) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            TextBlock tag = new TextBlock { Text = label, Foreground = BrushFromHex("#B7BDCA"),
                FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            g.Children.Add(tag);
            v.Percent = new TextBlock { Text = "\u2014", Foreground = BrushFromHex(accent), FontSize = 22,
                FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(v.Percent, 1); g.Children.Add(v.Percent);
            v.Reset = new TextBlock { Text = "\u2014", Foreground = BrushFromHex("#BEC4CF"), FontSize = 13,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(v.Reset, 2); g.Children.Add(v.Reset);
            parent.Children.Add(g);
            v.Track = new Border { Height = 6, CornerRadius = new CornerRadius(3), Background = BrushFromHex("#25FFFFFF"),
                Margin = new Thickness(2, 3, 2, 0), ClipToBounds = true };
            v.Fill = new Border { Width = 0, Height = 6, CornerRadius = new CornerRadius(3),
                HorizontalAlignment = HorizontalAlignment.Left, Background = BrushFromHex(accent) };
            v.Track.Child = v.Fill; parent.Children.Add(v.Track);
            return v;
        }

        private Button MakeButton(string glyph, string fg, string bg, string hover, double width, double height, double fontSize)
        {
            Button b = new Button {
                Content = glyph, Width = width, Height = height, FontSize = fontSize,
                FontWeight = FontWeights.SemiBold, Foreground = BrushFromHex(fg), Background = BrushFromHex(bg),
                BorderThickness = new Thickness(0), Cursor = Cursors.Hand, FocusVisualStyle = null
            };
            ControlTemplate tpl = new ControlTemplate(typeof(Button));
            FrameworkElementFactory border = new FrameworkElementFactory(typeof(Border));
            border.Name = "Surface";
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(10));
            border.SetBinding(Border.BackgroundProperty, new System.Windows.Data.Binding("Background") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            FrameworkElementFactory cp = new FrameworkElementFactory(typeof(ContentPresenter));
            cp.SetBinding(ContentPresenter.HorizontalAlignmentProperty, new System.Windows.Data.Binding("HorizontalContentAlignment") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            cp.SetBinding(ContentPresenter.MarginProperty, new System.Windows.Data.Binding("Padding") { RelativeSource = System.Windows.Data.RelativeSource.TemplatedParent });
            cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
            border.AppendChild(cp); tpl.VisualTree = border;
            Trigger t = new Trigger { Property = Button.IsMouseOverProperty, Value = true };
            t.Setters.Add(new Setter(Border.BackgroundProperty, BrushFromHex(hover), "Surface"));
            tpl.Triggers.Add(t);
            Trigger press = new Trigger { Property = Button.IsPressedProperty, Value = true };
            press.Setters.Add(new Setter(UIElement.OpacityProperty, .75, "Surface"));
            tpl.Triggers.Add(press);
            b.Template = tpl;
            b.HorizontalContentAlignment = HorizontalAlignment.Center;
            return b;
        }
        private void Bar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton == MouseButtonState.Pressed)
            {
                try { _dragging=true; DragMove(); DragFinished(); } catch { } finally { _dragging=false; }
            }
        }

        private void ToggleTopmost()
        {
            Topmost = !Topmost;
            lock (_stateLock)
            {
                _state.topmost = Topmost;
            }
            UpdatePinButtonVisual();
            SaveState();
        }

        private void UpdatePinButtonVisual()
        {
            if (_pinBtn != null)
            {
                _pinBtn.Foreground = Topmost ? BrushFromHex("#D4D9E4") : BrushFromHex("#777C89"); _pinBtn.Content = Topmost ? "\u25C6" : "\u25C7";
                _pinBtn.ToolTip = Topmost ? "当前已置顶（点击取消置顶）" : "未置顶（点击开启始终置顶）";
            }
            if (_topmostMenuItem != null) _topmostMenuItem.Checked = Topmost;
        }


        private void RestorePosition()
        {
            Rect wa = SystemParameters.WorkArea;
            Left = _state.hasPos ? _state.left : wa.Right-FullWidth-16;
            Top = _state.hasPos ? _state.top : wa.Top+20;
        }

        private void ResetPosition()
        {
            if(_animating) FinishDockMotion(); if(_collapsed){_collapsed=false; Content=_fullContent; MoveTo(_fullRect);} _edge="";
            Rect wa = ScreenArea(Forms.Screen.FromPoint(Forms.Cursor.Position));
            _fullRect=new Rect(wa.Right-FullWidth-16,wa.Top+20,FullWidth,_fullHeight);
            MoveTo(_fullRect); SavePosition();
        }

        private void SavePosition()
        {
            lock(_stateLock)
            {
                _state.left = _collapsed ? _fullRect.Left : Left;
                _state.top = _collapsed ? _fullRect.Top : Top;
                _state.hasPos = true;
                _state.dockEdge = _edge;
            }
            SaveState();
        }


        private void InitTrayIcon()
        {
            _trayIcon = new Forms.NotifyIcon();
            _trayIcon.Text = "AI Usage Bar (Gemini + GPT)";
            _trayIcon.Icon = CreateTrayIcon();
            _trayIcon.Visible = true;
            _trayIcon.DoubleClick += delegate
            {
                Dispatcher.Invoke(new Action(delegate
                {
                    if (IsVisible) Hide();
                    else { ShowExpanded(); }
                }));
            };

            Forms.ContextMenuStrip menu = new Forms.ContextMenuStrip();

            Forms.ToolStripMenuItem showItem = new Forms.ToolStripMenuItem("显示 / 隐藏悬浮条");
            showItem.Click += delegate
            {
                Dispatcher.Invoke(new Action(delegate
                {
                    if (IsVisible) Hide();
                    else { ShowExpanded(); }
                }));
            };
            menu.Items.Add(showItem);



            _topmostMenuItem = new Forms.ToolStripMenuItem("始终置顶");
            _topmostMenuItem.Checked = Topmost;
            _topmostMenuItem.Click += delegate
            {
                Dispatcher.Invoke(new Action(ToggleTopmost));
            };
            menu.Items.Add(_topmostMenuItem);

            Forms.ToolStripMenuItem resetPosItem = new Forms.ToolStripMenuItem("重置位置到右上角");
            resetPosItem.Click += delegate
            {
                Dispatcher.Invoke(new Action(delegate
                {
                    Show();
                    ResetPosition();
                }));
            };
            menu.Items.Add(resetPosItem);

            menu.Items.Add(new Forms.ToolStripSeparator());

            Forms.ToolStripMenuItem openGem = new Forms.ToolStripMenuItem("打开 Gemini 网页");
            openGem.Click += delegate { OpenUrl("https://gemini.google.com/app"); };
            menu.Items.Add(openGem);

            Forms.ToolStripMenuItem openGpt = new Forms.ToolStripMenuItem("打开 GPT 网页");
            openGpt.Click += delegate { OpenUrl("https://chatgpt.com/"); };
            menu.Items.Add(openGpt);

            menu.Items.Add(new Forms.ToolStripSeparator());

            Forms.ToolStripMenuItem exitItem = new Forms.ToolStripMenuItem("退出");
            exitItem.Click += delegate
            {
                Dispatcher.Invoke(new Action(ShutdownApp));
            };
            menu.Items.Add(exitItem);

            _trayIcon.ContextMenuStrip = menu;
        }

        private static Icon CreateTrayIcon()
        {
            Bitmap bmp = new Bitmap(16, 16);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
                g.Clear(System.Drawing.Color.FromArgb(20, 24, 38));
                using (SolidBrush b1 = new SolidBrush(System.Drawing.Color.FromArgb(110, 168, 254)))
                {
                    g.FillEllipse(b1, 2, 4, 6, 6);
                }
                using (SolidBrush b2 = new SolidBrush(System.Drawing.Color.FromArgb(16, 185, 129)))
                {
                    g.FillEllipse(b2, 8, 6, 6, 6);
                }
            }
            return System.Drawing.Icon.FromHandle(bmp.GetHicon());
        }

        private void ShutdownApp()
        {
            _running = false;
            try { if (_listenerV4 != null) _listenerV4.Stop(); } catch { }
            try { if (_listenerV6 != null) _listenerV6.Stop(); } catch { }
            try { if (_trayIcon != null) { _trayIcon.Visible = false; _trayIcon.Dispose(); } } catch { }
            SaveState();
            Application.Current.Shutdown();
        }

        private static void OpenUrl(string url)
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = url,
                    UseShellExecute = true
                });
            }
            catch { }
        }

        private void StartLocalServer()
        {
            _serverThreadV4 = new Thread(delegate () { ServerLoop(IPAddress.Loopback, true); });
            _serverThreadV4.IsBackground = true;
            _serverThreadV4.Start();

            _serverThreadV6 = new Thread(delegate () { ServerLoop(IPAddress.IPv6Loopback, false); });
            _serverThreadV6.IsBackground = true;
            _serverThreadV6.Start();
        }

        private void ServerLoop(IPAddress bindAddr, bool isPrimary)
        {
            TcpListener listener = null;
            try
            {
                listener = new TcpListener(bindAddr, ListenPort);
                listener.Start();
                if (isPrimary) _listenerV4 = listener;
                else _listenerV6 = listener;
            }
            catch (Exception ex)
            {
                if (isPrimary)
                {
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        _bridgeStatusDot.Fill = BrushFromHex("#EF4444");
                        _bridgeStatusText.Text = "端口占用: " + ex.Message;
                    }));
                }
                return;
            }

            while (_running)
            {
                try
                {
                    TcpClient client = listener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(HandleClient, client);
                }
                catch
                {
                    if (!_running) break;
                }
            }
        }

        private void HandleClient(object obj)
        {
            TcpClient client = (TcpClient)obj;
            try
            {
                client.ReceiveTimeout = 3000;
                client.SendTimeout = 3000;
                using (NetworkStream ns = client.GetStream())
                {
                    byte[] buf = new byte[65536];
                    int total = 0;
                    int headerEnd = -1;
                    int contentLength = 0;

                    while (total < buf.Length)
                    {
                        int read = ns.Read(buf, total, buf.Length - total);
                        if (read <= 0) break;
                        total += read;
                        if (headerEnd < 0)
                        {
                            string partial = Encoding.UTF8.GetString(buf, 0, total);
                            int idx = partial.IndexOf("\r\n\r\n", StringComparison.Ordinal);
                            if (idx >= 0)
                            {
                                headerEnd = idx + 4;
                                string[] lines = partial.Substring(0, idx).Split(new[] { "\r\n" }, StringSplitOptions.None);
                                foreach (string line in lines)
                                {
                                    if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                                    {
                                        int.TryParse(line.Substring(15).Trim(), out contentLength);
                                    }
                                }
                            }
                        }
                        if (headerEnd >= 0 && total >= headerEnd + contentLength) break;
                    }

                    if (total <= 0) return;

                    string raw = Encoding.UTF8.GetString(buf, 0, total);
                    int firstCrLf = raw.IndexOf("\r\n", StringComparison.Ordinal);
                    if (firstCrLf <= 0) return;
                    string requestLine = raw.Substring(0, firstCrLf);
                    string[] parts = requestLine.Split(' ');
                    string method = parts.Length > 0 ? parts[0].ToUpperInvariant() : "";
                    string path = parts.Length > 1 ? parts[1] : "/";

                    if (method == "OPTIONS")
                    {
                        WriteHttpResponse(ns, "403 Forbidden", "{}");
                        return;
                    }

                    if (method == "GET" && path.StartsWith("/status"))
                    {
                        string payload;
                        lock (_stateLock)
                        {
                            payload = _json.Serialize(new
                            {
                                ok = true,
                                gemini = _state.gemini,
                                chatgpt = _state.chatgpt
                            });
                        }
                        WriteHttpResponse(ns, "200 OK", payload);
                        return;
                    }

                    if (method == "POST" && path == "/update")
                    {
                        string headerText = headerEnd >= 0 ? raw.Substring(0, headerEnd) : ""; if (headerText.IndexOf("\r\nX-AI-Usage-Bridge: v2\r\n", StringComparison.OrdinalIgnoreCase) < 0) { WriteHttpResponse(ns, "403 Forbidden", "{}"); return; } string body = headerEnd >= 0 && headerEnd <= total
                            ? Encoding.UTF8.GetString(buf, headerEnd, total - headerEnd)
                            : "";
                        ProviderSnapshot snap = _json.Deserialize<ProviderSnapshot>(body);
                        if (snap != null && !string.IsNullOrEmpty(snap.provider))
                        {
                            snap.account = null; if (snap.updatedAt <= 0) snap.updatedAt = NowMs();
                            lock (_stateLock)
                            {
                                if (string.Equals(snap.provider, "gemini", StringComparison.OrdinalIgnoreCase))
                                {
                                    if (_state.gemini == null || snap.updatedAt >= _state.gemini.updatedAt) _state.gemini = snap;
                                }
                                else if (string.Equals(snap.provider, "chatgpt", StringComparison.OrdinalIgnoreCase))
                                {
                                    if (_state.chatgpt == null || ((snap.session != null || snap.weekly != null) && snap.updatedAt >= _state.chatgpt.updatedAt)) _state.chatgpt = snap;
                                }
                            }
                            SaveState();
                            Dispatcher.BeginInvoke(new Action(RefreshUI));
                            WriteHttpResponse(ns, "200 OK", "{\"ok\":true}");
                            return;
                        }
                        WriteHttpResponse(ns, "400 Bad Request", "{\"ok\":false,\"error\":\"invalid payload\"}");
                        return;
                    }

                    WriteHttpResponse(ns, "404 Not Found", "{\"ok\":false}");
                }
            }
            catch { }
            finally
            {
                try { client.Close(); } catch { }
            }
        }

        private static void WriteHttpResponse(NetworkStream ns, string status, string body)
        {
            byte[] bodyBytes = Encoding.UTF8.GetBytes(body ?? "");
            string headers =
                "HTTP/1.1 " + status + "\r\n" +
                "Content-Type: application/json; charset=utf-8\r\n" +
                "Content-Length: " + bodyBytes.Length + "\r\n" +
                "Connection: close\r\n\r\n";
            byte[] headerBytes = Encoding.ASCII.GetBytes(headers);
            ns.Write(headerBytes, 0, headerBytes.Length);
            if (bodyBytes.Length > 0) ns.Write(bodyBytes, 0, bodyBytes.Length);
        }


        private void RefreshUI()
        {
            ProviderSnapshot gem, gpt;
            lock (_stateLock) { gem = _state.gemini; gpt = _state.chatgpt; }
            long now = NowMs();
            UpdateMetric(_gem5, gem, gem == null ? null : gem.session, now);
            UpdateMetric(_gem7, gem, gem == null ? null : gem.weekly, now);
            UpdateMetric(_gpt5, gpt, gpt == null ? null : gpt.session, now);
            UpdateMetric(_gpt7, gpt, gpt == null ? null : gpt.weekly, now);
        }

        private void UpdateMetric(MetricView view, ProviderSnapshot snap, WindowMetric m, long now)
        {
            bool valid = m != null && (m.hasPct || m.limit > 0) && !double.IsNaN(m.pct);
            bool expired = m != null && m.resetAt > 0 && m.resetAt <= now;
            if (!valid || expired)
            {
                view.Percent.Text = "\u2014";
                view.Reset.Text = expired ? "待刷新" : "\u2014";
                view.Fill.Width = 0;
                view.Percent.Opacity = .6;
            }
            else
            {
                double remaining = 100.0 - ClampPct(m);
                view.Percent.Text = string.Format("{0:0}%", remaining);
                view.Reset.Text = m.resetAt > 0 ? "\u21BB " + FormatDuration(m.resetAt - now) : "\u2014";
                double width = view.Track.ActualWidth > 0 ? view.Track.ActualWidth : 210;
                view.Fill.Width = Math.Max(0, width * remaining / 100);
                view.Percent.Opacity = 1;
            }
            string status = snap == null || !valid ? "尚未获取数据" : (expired ? "已到重置时间，等待网页刷新" : (now - snap.updatedAt > 300000 ? "缓存数据 · 打开用量页可刷新" : "剩余比例 · 距重置时间"));
            view.Track.ToolTip = view.Percent.ToolTip = view.Reset.ToolTip = status;
        }

        private static double ClampPct(WindowMetric m)
        {
            double pct = m.pct;
            if (!m.hasPct && m.limit > 0)
            {
                pct = (m.used * 100.0) / m.limit;
            }
            if (pct < 0) pct = 0;
            if (pct > 100) pct = 100;
            return pct;
        }

        private static string FormatPctCompact(WindowMetric m)
        {
            if (!m.hasPct && m.limit > 0)
            {
                return string.Format("{0}/{1}", m.used, m.limit);
            }
            double p = ClampPct(m);
            return string.Format("{0:0}%", 100.0 - p);
        }

        private static string FormatPctDetail(WindowMetric m)
        {
            double p = ClampPct(m);
            if (!m.hasPct && m.limit > 0)
            {
                return string.Format("{0}/{1} ({2:0}%)", m.used, m.limit, p);
            }
            return string.Format("{0:0}%", 100.0 - p);
        }

        private static SolidColorBrush LevelColor(double pct, string defaultAccent)
        {
            
            
            return BrushFromHex(defaultAccent);
        }

        private static string FormatTier(string tier)
        {
            if (string.IsNullOrEmpty(tier)) return "";
            string t = tier.Trim().ToUpperInvariant();
            if (t == "ULTRA_LITE") return "ULTRA LITE";
            return t;
        }

        private static string FormatCountdownShort(long resetAt, long now)
        {
            if (resetAt <= 0) return "";
            long rem = resetAt - now;
            if (rem <= 0) return "待同步";
            return FormatDuration(rem);
        }

        private static string FormatDuration(long ms)
        {
            if (ms < 0) ms = 0;
            long totalMin = (long)Math.Ceiling(ms / 60000.0);
            long days = totalMin / (60 * 24);
            long hours = (totalMin % (60 * 24)) / 60;
            long mins = totalMin % 60;
            if (days > 0) return string.Format("{0}d {1}h", days, hours);
            if (hours > 0) return string.Format("{0}h {1}m", hours, mins);
            return string.Format("{0}m", mins);
        }

        private static string FormatLocalTime(long epochMs)
        {
            if (epochMs <= 0) return "--:--";
            DateTime dt = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(epochMs).ToLocalTime();
            return dt.ToString("HH:mm:ss");
        }

        private static string FormatResetClock(long epochMs)
        {
            DateTime dt = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(epochMs).ToLocalTime();
            if (dt.Date == DateTime.Now.Date) return dt.ToString("HH:mm");
            return dt.ToString("MM-dd HH:mm");
        }

        private static long NowMs()
        {
            return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
        }

        private void LoadState()
        {
            _state = new AppState { topmost = true };
            try
            {
                if (File.Exists(_statePath))
                {
                    string txt = File.ReadAllText(_statePath, Encoding.UTF8);
                    AppState loaded = _json.Deserialize<AppState>(txt);
                    if (loaded != null) { _state = loaded; if (_state.gemini != null) _state.gemini.account = null; if (_state.chatgpt != null) _state.chatgpt.account = null; }
                }
            }
            catch { }
        }

        private void SaveState()
        {
            if(_previewMode)return;
            try
            {
                string txt;
                lock (_stateLock)
                {
                    txt = _json.Serialize(_state);
                }
                File.WriteAllText(_statePath, txt, Encoding.UTF8);
            }
            catch { }
        }

        [STAThread]
        public static void Main()
        {

            if (Array.IndexOf(Environment.GetCommandLineArgs(), "--preview") >= 0)
            {
                // Render the actual WPF layout using local cached quota; do not start service or write state.
                Application previewApp = new Application();
                UsageBarWindow preview = new UsageBarWindow(true);
                FrameworkElement element = (FrameworkElement)preview.Content;
                element.Measure(new System.Windows.Size(preview.Width, double.PositiveInfinity));
                element.Arrange(new Rect(new System.Windows.Point(0,0), new System.Windows.Size(preview.Width, element.DesiredSize.Height)));
                element.UpdateLayout();
                preview.RefreshUI(); element.UpdateLayout();
                var image = new System.Windows.Media.Imaging.RenderTargetBitmap((int)Math.Ceiling(preview.Width), (int)Math.Ceiling(element.DesiredSize.Height), 96, 96, PixelFormats.Pbgra32);
                image.Render(element);
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
                using (FileStream fs = File.Create(System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "v2.4-preview.png"))) encoder.Save(fs);
                return;
            }

            if (Array.IndexOf(Environment.GetCommandLineArgs(), "--dock-test") >= 0)
            {
                Rect a = new Rect(-1920,0,1920,1040);
                string[] edges = {"left","right","top","bottom"};
                Rect[] inputs = {new Rect(-1904,200,630,190),new Rect(-645,200,630,190),new Rect(-1300,12,630,190),new Rect(-1300,835,630,190)};
                for(int i=0;i<4;i++)
                {
                    if(NearestEdge(inputs[i],a)!=edges[i]) Environment.Exit(10+i);
                    Rect full=FullAtEdge(a,inputs[i],edges[i]);
                    Rect tab=TabAtEdge(a,full,edges[i]);
                    if(!a.Contains(full)||!a.Contains(tab)||!full.Contains(tab)) Environment.Exit(20+i);
                    if(i<2 && (tab.Width!=TabDepth||tab.Height!=TabLength)) Environment.Exit(30+i);
                    if(i>=2 && (tab.Height!=TabDepth||tab.Width!=TabLength)) Environment.Exit(40+i);
                }
                if(NearestEdge(new Rect(-1200,300,630,190),a)!="") Environment.Exit(50);
                Environment.Exit(0);
            }


            if(Array.IndexOf(Environment.GetCommandLineArgs(),"--motion-test")>=0)
            {
                var app=new Application();
                var win=new UsageBarWindow(true);
                win._fullContent=(FrameworkElement)win.Content;
                win._fullHeight=190;
                win._dockArea=new Rect(0,0,1920,1040);
                win._motionReady=true;
                foreach(string edge in new[]{"top","bottom","left","right"})
                {
                    win._edge=edge;
                    win._fullRect=FullAtEdge(win._dockArea,new Rect(400,250,FullWidth,190),edge);
                    win.MoveTo(win._fullRect);
                    win.CollapseDock();
                    win.ApplyMotionFrame(.5);
                    if(!win._animating||win.Width>FullWidth||win.Height>190)Environment.Exit(61);
                    win.FinishDockMotion();
                    if(!win._collapsed||win.Content==win._fullContent)Environment.Exit(62);
                    win.ExpandDock();
                    win.ApplyMotionFrame(.5);
                    win.FinishDockMotion();
                    if(win._collapsed||win.Content!=win._fullContent||win.Width!=FullWidth||win.Height!=190)Environment.Exit(63);
                }
                Environment.Exit(0);
            }

            bool createdNew;
            using (Mutex mutex = new Mutex(true, "AIUsageBar_SingleInstance_Mutex", out createdNew))
            {
                if (!createdNew)
                {
                    return;
                }
                Application app = new Application();
                app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                UsageBarWindow win = new UsageBarWindow();
                win.Show();
                app.Run();
            }
        }
    }
}
