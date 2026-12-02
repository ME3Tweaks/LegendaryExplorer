using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Xceed.Wpf.Toolkit
{
  /// <summary>
  /// Picks a color from any pixel on any monitor, showing a zoomed loupe beside the cursor. Left-click or Enter picks;
  /// right-click or Escape cancels; the mouse wheel cycles 1x1 / 3x3 / 5x5 averaging.
  /// </summary>
  /// <remarks>
  /// The clicks and keys are taken from every window with low-level input hooks. Windows silently removes a low-level hook
  /// whose callback doesn't return in time, so the hooks run on a thread of their own that only forwards input to the
  /// UI thread and is never kept waiting by it. That thread also removes the hooks itself on the click or key that ends
  /// picking, so a busy or hung UI thread can't leave every window's clicks swallowed.
  /// </remarks>
  public sealed class ScreenColorPicker
  {
    private const int GridCells = 11; // Must be odd so there is a true center pixel
    private const int CellPixelSize = 12;
    private const int GridDisplaySize = GridCells * CellPixelSize; // 132px
    private const int CursorOffsetPx = 22;

    private static readonly int[] SampleSizes = { 1, 3, 5 };

    // The pick in progress on this thread, which a new one there cancels. Per thread, as a pick is ended on its own.
    [ThreadStatic]
    private static ScreenColorPicker t_activeInstance;

    private readonly Action<Color> _onColorPreview;
    private readonly Action<Color> _onColorPicked;
    private readonly Action _onCancelled;
    private readonly Dispatcher _dispatcher;

    private Window _loupeWindow;
    private WriteableBitmap _loupeBitmap;
    private Rectangle _reticleOuter;
    private Rectangle _reticleInner;
    private SolidColorBrush _swatchBrush;
    private TextBlock _hexText;
    private TextBlock _rgbText;
    private TextBlock _hintText;

    // Owned by the hook thread, except _hookThreadId, which Stop reads to end it
    private IntPtr _mouseHook = IntPtr.Zero;
    private IntPtr _keyboardHook = IntPtr.Zero;
    private LowLevelProc _mouseHookProc;
    private LowLevelProc _keyboardHookProc;
    private uint _hookThreadId;
    private bool _pendingLeftCommit;
    private bool _pendingRightCancel;
    private bool _inputEnded;

    // GDI capture resources, made once per pick
    private IntPtr _memDc = IntPtr.Zero;
    private IntPtr _dibBitmap = IntPtr.Zero;
    private IntPtr _oldBitmap = IntPtr.Zero;
    private IntPtr _dibBits = IntPtr.Zero;
    private readonly byte[] _pixelBuffer = new byte[ GridCells * GridCells * 4 ];

    private int _sampleSizeIndex;
    private Color _currentColor = Colors.Black;
    private int _updateQueued;
    private volatile bool _disposed;

    private ScreenColorPicker( Action<Color> onColorPreview, Action<Color> onColorPicked, Action onCancelled )
    {
      _onColorPreview = onColorPreview;
      _onColorPicked = onColorPicked;
      _onCancelled = onCancelled;
      _dispatcher = Dispatcher.CurrentDispatcher;
    }

    /// <summary>
    /// Starts picking on the calling (UI) thread. Exactly one of <paramref name="onColorPicked"/> and
    /// <paramref name="onCancelled"/> is called when picking ends, including when it can't start.
    /// </summary>
    public static void StartPicking( Action<Color> onColorPreview, Action<Color> onColorPicked, Action onCancelled )
    {
      t_activeInstance?.Cancel();

      var picker = new ScreenColorPicker( onColorPreview, onColorPicked, onCancelled );
      t_activeInstance = picker;
      picker.Begin();
    }

    private void Begin()
    {
      if( !InitCaptureBuffer() || !InstallHooks() )
      {
        Cancel();
        return;
      }

      CreateLoupeWindow();
      _loupeWindow.Show();
      SampleAndRender();
    }

    private bool InitCaptureBuffer()
    {
      IntPtr screenDc = GetDC( IntPtr.Zero );
      if( screenDc == IntPtr.Zero )
        return false;

      try
      {
        _memDc = CreateCompatibleDC( screenDc );
        if( _memDc == IntPtr.Zero )
          return false;

        var bmi = new BITMAPINFO
        {
          bmiHeader = new BITMAPINFOHEADER
          {
            biSize = ( uint )Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = GridCells,
            biHeight = -GridCells, // top-down DIB
            biPlanes = 1,
            biBitCount = 32,
            biCompression = BI_RGB
          }
        };

        _dibBitmap = CreateDIBSection( _memDc, ref bmi, DIB_RGB_COLORS, out _dibBits, IntPtr.Zero, 0 );
        if( _dibBitmap == IntPtr.Zero || _dibBits == IntPtr.Zero )
          return false;

        _oldBitmap = SelectObject( _memDc, _dibBitmap );
        return true;
      }
      finally
      {
        ReleaseDC( IntPtr.Zero, screenDc );
      }
    }

    /// <summary>Starts the hook thread and waits for it to install both hooks; false if either couldn't be.</summary>
    private bool InstallHooks()
    {
      _mouseHookProc = MouseHookCallback;
      _keyboardHookProc = KeyboardHookCallback;

      bool installed = false;
      using var ready = new ManualResetEventSlim();
      var thread = new Thread( () =>
      {
        _hookThreadId = GetCurrentThreadId();
        // Makes the thread's message queue, so Stop's WM_QUIT can be posted to it from here on
        PeekMessage( out _, IntPtr.Zero, 0, 0, PM_NOREMOVE );
        // Its cursor positions are physical pixels, as the capture's are (see GetPhysicalCursorPos)
        SetThreadDpiAwarenessContext( DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 );

        IntPtr module = GetModuleHandle( null );
        _mouseHook = SetWindowsHookEx( WH_MOUSE_LL, _mouseHookProc, module, 0 );
        _keyboardHook = SetWindowsHookEx( WH_KEYBOARD_LL, _keyboardHookProc, module, 0 );
        installed = _mouseHook != IntPtr.Zero && _keyboardHook != IntPtr.Zero;
        ready.Set();

        // The hook callbacks run inside GetMessage
        if( installed )
        {
          while( GetMessage( out _, IntPtr.Zero, 0, 0 ) > 0 )
          {
          }
        }
        Unhook();
      } )
      {
        IsBackground = true,
        Name = "Eyedropper input hooks"
      };
      thread.Start();
      ready.Wait();
      return installed;
    }

    private void CreateLoupeWindow()
    {
      _loupeBitmap = new WriteableBitmap( GridCells, GridCells, 96, 96, PixelFormats.Bgra32, null );

      var loupeImage = new Image
      {
        Width = GridDisplaySize,
        Height = GridDisplaySize,
        Source = _loupeBitmap,
        Stretch = Stretch.Fill
      };
      RenderOptions.SetBitmapScalingMode( loupeImage, BitmapScalingMode.NearestNeighbor );

      var gridCanvas = new Canvas
      {
        Width = GridDisplaySize,
        Height = GridDisplaySize,
        IsHitTestVisible = false
      };

      // Subtle 1px pixel grid lines
      var gridBrush = new SolidColorBrush( Color.FromArgb( 48, 255, 255, 255 ) );
      gridBrush.Freeze();
      for( int i = 1; i < GridCells; i++ )
      {
        double pos = i * CellPixelSize;
        gridCanvas.Children.Add( new Line { X1 = pos, Y1 = 0, X2 = pos, Y2 = GridDisplaySize, Stroke = gridBrush, StrokeThickness = 0.5 } );
        gridCanvas.Children.Add( new Line { X1 = 0, Y1 = pos, X2 = GridDisplaySize, Y2 = pos, Stroke = gridBrush, StrokeThickness = 0.5 } );
      }

      _reticleOuter = new Rectangle
      {
        Stroke = Brushes.Black,
        StrokeThickness = 2,
        SnapsToDevicePixels = true
      };
      _reticleInner = new Rectangle
      {
        Stroke = Brushes.White,
        StrokeThickness = 1,
        SnapsToDevicePixels = true
      };
      gridCanvas.Children.Add( _reticleOuter );
      gridCanvas.Children.Add( _reticleInner );

      var imageHost = new Grid
      {
        Width = GridDisplaySize,
        Height = GridDisplaySize,
        ClipToBounds = true
      };
      imageHost.Children.Add( loupeImage );
      imageHost.Children.Add( gridCanvas );

      var imageBorder = new Border
      {
        BorderBrush = new SolidColorBrush( Color.FromRgb( 0x55, 0x55, 0x58 ) ),
        BorderThickness = new Thickness( 1 ),
        Child = imageHost
      };

      _swatchBrush = new SolidColorBrush( Colors.Black );
      var swatchBorder = new Border
      {
        Width = 28,
        Height = 28,
        CornerRadius = new CornerRadius( 3 ),
        BorderBrush = new SolidColorBrush( Color.FromRgb( 0x80, 0x80, 0x84 ) ),
        BorderThickness = new Thickness( 1 ),
        Background = _swatchBrush,
        Margin = new Thickness( 0, 0, 8, 0 )
      };

      _hexText = new TextBlock
      {
        Foreground = Brushes.White,
        FontFamily = new FontFamily( "Consolas" ),
        FontWeight = FontWeights.SemiBold,
        FontSize = 11.5,
        Text = "#000000"
      };

      _rgbText = new TextBlock
      {
        Foreground = new SolidColorBrush( Color.FromRgb( 0xB8, 0xB8, 0xBC ) ),
        FontFamily = new FontFamily( "Consolas" ),
        FontSize = 10,
        Text = "0, 0, 0"
      };

      var textStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
      textStack.Children.Add( _hexText );
      textStack.Children.Add( _rgbText );

      var infoRow = new DockPanel { Margin = new Thickness( 0, 6, 0, 0 ) };
      DockPanel.SetDock( swatchBorder, Dock.Left );
      infoRow.Children.Add( swatchBorder );
      infoRow.Children.Add( textStack );

      _hintText = new TextBlock
      {
        Foreground = new SolidColorBrush( Color.FromRgb( 0x9A, 0x9A, 0x9E ) ),
        FontSize = 9.5,
        Margin = new Thickness( 0, 5, 0, 0 ),
        HorizontalAlignment = HorizontalAlignment.Center
      };
      UpdateReticleVisual();

      var rootStack = new StackPanel();
      rootStack.Children.Add( imageBorder );
      rootStack.Children.Add( infoRow );
      rootStack.Children.Add( _hintText );

      var card = new Border
      {
        Background = new SolidColorBrush( Color.FromArgb( 0xF2, 0x20, 0x20, 0x24 ) ),
        BorderBrush = new SolidColorBrush( Color.FromRgb( 0x6A, 0x6A, 0x70 ) ),
        BorderThickness = new Thickness( 1 ),
        CornerRadius = new CornerRadius( 6 ),
        Padding = new Thickness( 7 ),
        Margin = new Thickness( 8 ),
        Child = rootStack,
        Effect = new DropShadowEffect
        {
          BlurRadius = 10,
          ShadowDepth = 2,
          Opacity = 0.55,
          Color = Colors.Black
        }
      };

      _loupeWindow = new Window
      {
        WindowStyle = WindowStyle.None,
        AllowsTransparency = true,
        Background = Brushes.Transparent,
        Topmost = true,
        ShowInTaskbar = false,
        ShowActivated = false,
        Focusable = false,
        ResizeMode = ResizeMode.NoResize,
        SizeToContent = SizeToContent.WidthAndHeight,
        IsHitTestVisible = false,
        Content = card
      };

      _loupeWindow.SourceInitialized += OnLoupeSourceInitialized;
    }

    private void OnLoupeSourceInitialized( object sender, EventArgs e )
    {
      var hwnd = new WindowInteropHelper( _loupeWindow ).Handle;
      int exStyle = GetWindowLong( hwnd, GWL_EXSTYLE );
      SetWindowLong( hwnd, GWL_EXSTYLE, exStyle | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE );
    }

    private void UpdateReticleVisual()
    {
      int sampleSize = SampleSizes[ _sampleSizeIndex ];
      int halfCells = sampleSize / 2;
      int centerCell = GridCells / 2;
      double start = ( centerCell - halfCells ) * CellPixelSize;
      double size = sampleSize * CellPixelSize;

      _reticleOuter.Width = size + 2;
      _reticleOuter.Height = size + 2;
      Canvas.SetLeft( _reticleOuter, start - 1 );
      Canvas.SetTop( _reticleOuter, start - 1 );

      _reticleInner.Width = size;
      _reticleInner.Height = size;
      Canvas.SetLeft( _reticleInner, start );
      Canvas.SetTop( _reticleInner, start );

      _hintText.Text = $"{sampleSize}×{sampleSize}  ·  Wheel: Avg  ·  Esc";
    }

    // Runs on the hook thread
    private void Unhook()
    {
      if( _mouseHook != IntPtr.Zero )
        UnhookWindowsHookEx( _mouseHook );
      if( _keyboardHook != IntPtr.Zero )
        UnhookWindowsHookEx( _keyboardHook );
      _mouseHook = _keyboardHook = IntPtr.Zero;
    }

    // Runs on the hook thread: the click or key that ends picking stops taking input at once, then tells the UI thread
    private void EndInput( bool commit )
    {
      _inputEnded = true;
      Unhook();
      PostQuitMessage( 0 );
      if( commit )
      {
        GetCursorPos( out POINT cursor );
        _dispatcher.BeginInvoke( DispatcherPriority.Send, new Action( () => Commit( cursor ) ) );
      }
      else
      {
        _dispatcher.BeginInvoke( DispatcherPriority.Send, new Action( Cancel ) );
      }
    }

    // Runs on the hook thread
    private IntPtr MouseHookCallback( int nCode, IntPtr wParam, IntPtr lParam )
    {
      if( nCode >= 0 && !_disposed && !_inputEnded )
      {
        switch( wParam.ToInt32() )
        {
          case WM_MOUSEMOVE:
            QueueSampleUpdate();
            break;

          case WM_LBUTTONDOWN:
            _pendingLeftCommit = true;
            return ( IntPtr )1; // Swallow click

          case WM_LBUTTONUP:
            if( _pendingLeftCommit )
            {
              _pendingLeftCommit = false;
              EndInput( commit: true );
              return ( IntPtr )1;
            }
            break;

          case WM_RBUTTONDOWN:
            _pendingRightCancel = true;
            return ( IntPtr )1;

          case WM_RBUTTONUP:
            if( _pendingRightCancel )
            {
              _pendingRightCancel = false;
              EndInput( commit: false );
              return ( IntPtr )1;
            }
            break;

          case WM_MOUSEWHEEL:
            var hookStruct = Marshal.PtrToStructure<MSLLHOOKSTRUCT>( lParam );
            int delta = ( short )( ( hookStruct.mouseData >> 16 ) & 0xFFFF );
            _dispatcher.BeginInvoke( DispatcherPriority.Input, new Action( () => CycleSampleSize( delta ) ) );
            return ( IntPtr )1;
        }
      }

      return CallNextHookEx( IntPtr.Zero, nCode, wParam, lParam );
    }

    // Runs on the hook thread
    private IntPtr KeyboardHookCallback( int nCode, IntPtr wParam, IntPtr lParam )
    {
      if( nCode >= 0 && !_disposed && !_inputEnded )
      {
        int msg = wParam.ToInt32();
        if( msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN )
        {
          int vkCode = Marshal.ReadInt32( lParam );
          if( vkCode == VK_ESCAPE || vkCode == VK_RETURN )
          {
            EndInput( commit: vkCode == VK_RETURN );
            return ( IntPtr )1;
          }
        }
      }

      return CallNextHookEx( IntPtr.Zero, nCode, wParam, lParam );
    }

    // Runs on the hook thread: at most one sample is queued however fast the mouse moves
    private void QueueSampleUpdate()
    {
      if( Interlocked.Exchange( ref _updateQueued, 1 ) == 1 )
        return;

      _dispatcher.BeginInvoke( DispatcherPriority.Render, new Action( () =>
      {
        Interlocked.Exchange( ref _updateQueued, 0 );
        SampleAndRender();
      } ) );
    }

    private void CycleSampleSize( int wheelDelta )
    {
      if( _disposed )
        return;

      int dir = wheelDelta > 0 ? 1 : -1;
      _sampleSizeIndex = ( _sampleSizeIndex + dir + SampleSizes.Length ) % SampleSizes.Length;
      UpdateReticleVisual();
      SampleAndRender();
    }

    /// <summary>
    /// Samples the screen around the cursor, shows it in the loupe and previews it. If that throws (a preview callback
    /// can), picking is cancelled so the hooks don't keep swallowing every click, and the exception carries on. When the
    /// screen can't be read (the secure desktop of a UAC prompt or the lock screen is up), nothing is sampled, and false
    /// is returned: the loupe keeps what it last showed.
    /// </summary>
    private void SampleAndRender()
    {
      SampleAndRender( GetPhysicalCursorPos() );
    }

    private bool SampleAndRender( POINT cursor )
    {
      if( _disposed )
        return false;

      try
      {
        if( !CaptureAround( cursor ) )
          return false;
        _loupeBitmap.WritePixels( new Int32Rect( 0, 0, GridCells, GridCells ), _pixelBuffer, GridCells * 4, 0 );

        // Average pixels in the selected sample window around the center
        int half = GridCells / 2;
        int radius = SampleSizes[ _sampleSizeIndex ] / 2;
        int sumR = 0, sumG = 0, sumB = 0, count = 0;
        for( int dy = -radius; dy <= radius; dy++ )
        {
          for( int dx = -radius; dx <= radius; dx++ )
          {
            int idx = ( ( half + dy ) * GridCells + half + dx ) * 4;
            sumB += _pixelBuffer[ idx ];
            sumG += _pixelBuffer[ idx + 1 ];
            sumR += _pixelBuffer[ idx + 2 ];
            count++;
          }
        }

        byte r = ( byte )Math.Round( ( double )sumR / count );
        byte g = ( byte )Math.Round( ( double )sumG / count );
        byte b = ( byte )Math.Round( ( double )sumB / count );

        _currentColor = Color.FromRgb( r, g, b );
        _swatchBrush.Color = _currentColor;
        _hexText.Text = $"#{r:X2}{g:X2}{b:X2}";
        _rgbText.Text = $"{r}, {g}, {b}";

        PositionLoupeWindow();
        _onColorPreview?.Invoke( _currentColor );
        return true;
      }
      catch
      {
        Cancel();
        throw;
      }
    }

    /// <summary>
    /// The cursor in physical pixels. This process isn't per-monitor DPI aware, so on a monitor whose DPI isn't the
    /// system's, its cursor positions and screen captures are scaled; both are made per-monitor aware instead.
    /// </summary>
    private static POINT GetPhysicalCursorPos()
    {
      IntPtr previousContext = SetThreadDpiAwarenessContext( DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 );
      try
      {
        GetCursorPos( out POINT cursor );
        return cursor;
      }
      finally
      {
        // Zero when the call isn't supported (before Windows 10 1607); the thread's context was then never changed
        if( previousContext != IntPtr.Zero )
          SetThreadDpiAwarenessContext( previousContext );
      }
    }

    /// <summary>
    /// Copies the pixels around a physical screen point (see <see cref="GetPhysicalCursorPos"/>) into <see cref="_pixelBuffer"/>.
    /// False, with the buffer left as it was, when the screen can't be read.
    /// </summary>
    private bool CaptureAround( POINT cursor )
    {
      IntPtr previousContext = SetThreadDpiAwarenessContext( DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 );
      try
      {
        int half = GridCells / 2;
        IntPtr screenDc = GetDC( IntPtr.Zero );
        if( screenDc == IntPtr.Zero )
          return false;
        try
        {
          if( !BitBlt( _memDc, 0, 0, GridCells, GridCells, screenDc, cursor.X - half, cursor.Y - half, SRCCOPY | CAPTUREBLT ) )
            return false;
        }
        finally
        {
          ReleaseDC( IntPtr.Zero, screenDc );
        }
      }
      finally
      {
        // Zero when the call isn't supported (before Windows 10 1607); the thread's context was then never changed
        if( previousContext != IntPtr.Zero )
          SetThreadDpiAwarenessContext( previousContext );
      }

      // GDI may batch the copy; the DIB's memory only has its pixels once the batch is flushed
      GdiFlush();
      Marshal.Copy( _dibBits, _pixelBuffer, 0, _pixelBuffer.Length );

      // Force opaque alpha in the preview buffer (BitBlt desktop alpha can be 0)
      for( int i = 3; i < _pixelBuffer.Length; i += 4 )
      {
        _pixelBuffer[ i ] = 255;
      }
      return true;
    }

    /// <summary>Puts the loupe beside the cursor, inside the cursor's monitor. Uses this process's own (scaled) coordinates, as the loupe is its window.</summary>
    private void PositionLoupeWindow()
    {
      var hwnd = new WindowInteropHelper( _loupeWindow ).Handle;
      if( hwnd == IntPtr.Zero || !GetCursorPos( out POINT cursor ) )
        return;

      var source = PresentationSource.FromVisual( _loupeWindow );
      double dpiX = source?.CompositionTarget?.TransformToDevice.M11 ?? 1.0;
      double dpiY = source?.CompositionTarget?.TransformToDevice.M22 ?? 1.0;
      int winW = ( int )Math.Ceiling( _loupeWindow.ActualWidth * dpiX );
      int winH = ( int )Math.Ceiling( _loupeWindow.ActualHeight * dpiY );

      int x = cursor.X + CursorOffsetPx;
      int y = cursor.Y + CursorOffsetPx;

      IntPtr hMon = MonitorFromPoint( cursor, MONITOR_DEFAULTTONEAREST );
      var monInfo = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
      if( GetMonitorInfo( hMon, ref monInfo ) )
      {
        var bounds = monInfo.rcMonitor;
        if( x + winW > bounds.Right )
          x = cursor.X - CursorOffsetPx - winW;
        if( y + winH > bounds.Bottom )
          y = cursor.Y - CursorOffsetPx - winH;

        x = Math.Clamp( x, bounds.Left, Math.Max( bounds.Left, bounds.Right - winW ) );
        y = Math.Clamp( y, bounds.Top, Math.Max( bounds.Top, bounds.Bottom - winH ) );
      }

      SetWindowPos( hwnd, HWND_TOPMOST, x, y, 0, 0, SWP_NOSIZE | SWP_NOACTIVATE );
    }

    /// <summary>Picks the color at the point the hook thread was clicked or keyed at</summary>
    private void Commit( POINT cursor )
    {
      if( _disposed )
        return;

      // Where the screen can't be read, what the loupe last showed was elsewhere: nothing is picked
      if( !SampleAndRender( cursor ) )
      {
        Cancel();
        return;
      }

      Color picked = _currentColor;
      Stop();
      _onColorPicked?.Invoke( picked );
    }

    private void Cancel()
    {
      if( _disposed )
        return;

      Stop();
      _onCancelled?.Invoke();
    }

    private void Stop()
    {
      if( _disposed )
        return;
      _disposed = true;

      if( ReferenceEquals( t_activeInstance, this ) )
        t_activeInstance = null;

      // The hook thread unhooks and ends once its message loop sees this, if it hasn't already
      if( _hookThreadId != 0 )
        PostThreadMessage( _hookThreadId, WM_QUIT, IntPtr.Zero, IntPtr.Zero );

      if( _loupeWindow != null )
      {
        _loupeWindow.SourceInitialized -= OnLoupeSourceInitialized;
        _loupeWindow.Close();
        _loupeWindow = null;
      }

      if( _memDc != IntPtr.Zero )
      {
        if( _oldBitmap != IntPtr.Zero )
        {
          SelectObject( _memDc, _oldBitmap );
          _oldBitmap = IntPtr.Zero;
        }
        DeleteDC( _memDc );
        _memDc = IntPtr.Zero;
      }

      if( _dibBitmap != IntPtr.Zero )
      {
        DeleteObject( _dibBitmap );
        _dibBitmap = IntPtr.Zero;
        _dibBits = IntPtr.Zero;
      }
    }

    #region Win32 Interop

    private const int WH_KEYBOARD_LL = 13;
    private const int WH_MOUSE_LL = 14;
    private const int WM_QUIT = 0x0012;
    private const int WM_MOUSEMOVE = 0x0200;
    private const int WM_LBUTTONDOWN = 0x0201;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONDOWN = 0x0204;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_MOUSEWHEEL = 0x020A;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int VK_ESCAPE = 0x1B;
    private const int VK_RETURN = 0x0D;
    private const uint PM_NOREMOVE = 0x0000;

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private const uint SRCCOPY = 0x00CC0020;
    private const uint CAPTUREBLT = 0x40000000;
    private const uint BI_RGB = 0;
    private const uint DIB_RGB_COLORS = 0;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOACTIVATE = 0x0010;
    private static readonly IntPtr HWND_TOPMOST = new IntPtr( -1 );
    private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new IntPtr( -4 );

    private delegate IntPtr LowLevelProc( int nCode, IntPtr wParam, IntPtr lParam );

    [StructLayout( LayoutKind.Sequential )]
    private struct POINT
    {
      public int X;
      public int Y;
    }

    [StructLayout( LayoutKind.Sequential )]
    private struct RECT
    {
      public int Left;
      public int Top;
      public int Right;
      public int Bottom;
    }

    [StructLayout( LayoutKind.Sequential )]
    private struct MONITORINFO
    {
      public int cbSize;
      public RECT rcMonitor;
      public RECT rcWork;
      public uint dwFlags;
    }

    [StructLayout( LayoutKind.Sequential )]
    private struct MSLLHOOKSTRUCT
    {
      public POINT pt;
      public uint mouseData;
      public uint flags;
      public uint time;
      public IntPtr dwExtraInfo;
    }

    [StructLayout( LayoutKind.Sequential )]
    private struct MSG
    {
      public IntPtr hwnd;
      public uint message;
      public IntPtr wParam;
      public IntPtr lParam;
      public uint time;
      public POINT pt;
    }

    [StructLayout( LayoutKind.Sequential )]
    private struct BITMAPINFOHEADER
    {
      public uint biSize;
      public int biWidth;
      public int biHeight;
      public ushort biPlanes;
      public ushort biBitCount;
      public uint biCompression;
      public uint biSizeImage;
      public int biXPelsPerMeter;
      public int biYPelsPerMeter;
      public uint biClrUsed;
      public uint biClrImportant;
    }

    [StructLayout( LayoutKind.Sequential )]
    private struct BITMAPINFO
    {
      public BITMAPINFOHEADER bmiHeader;
      public uint bmiColors;
    }

    [DllImport( "user32.dll", SetLastError = true )]
    private static extern IntPtr SetWindowsHookEx( int idHook, LowLevelProc lpfn, IntPtr hMod, uint dwThreadId );

    [DllImport( "user32.dll", SetLastError = true )]
    [return: MarshalAs( UnmanagedType.Bool )]
    private static extern bool UnhookWindowsHookEx( IntPtr hhk );

    [DllImport( "user32.dll" )]
    private static extern IntPtr CallNextHookEx( IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam );

    [DllImport( "user32.dll" )]
    private static extern int GetMessage( out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax );

    [DllImport( "user32.dll" )]
    [return: MarshalAs( UnmanagedType.Bool )]
    private static extern bool PeekMessage( out MSG lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax, uint wRemoveMsg );

    [DllImport( "user32.dll" )]
    private static extern void PostQuitMessage( int nExitCode );

    [DllImport( "user32.dll" )]
    [return: MarshalAs( UnmanagedType.Bool )]
    private static extern bool PostThreadMessage( uint idThread, int msg, IntPtr wParam, IntPtr lParam );

    [DllImport( "kernel32.dll" )]
    private static extern uint GetCurrentThreadId();

    [DllImport( "kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true )]
    private static extern IntPtr GetModuleHandle( string lpModuleName );

    [DllImport( "user32.dll" )]
    private static extern IntPtr SetThreadDpiAwarenessContext( IntPtr dpiContext );

    [DllImport( "user32.dll" )]
    [return: MarshalAs( UnmanagedType.Bool )]
    private static extern bool GetCursorPos( out POINT lpPoint );

    [DllImport( "user32.dll" )]
    private static extern IntPtr GetDC( IntPtr hWnd );

    [DllImport( "user32.dll" )]
    private static extern int ReleaseDC( IntPtr hWnd, IntPtr hDC );

    [DllImport( "gdi32.dll" )]
    private static extern IntPtr CreateCompatibleDC( IntPtr hdc );

    [DllImport( "gdi32.dll" )]
    [return: MarshalAs( UnmanagedType.Bool )]
    private static extern bool DeleteDC( IntPtr hdc );

    [DllImport( "gdi32.dll" )]
    private static extern IntPtr CreateDIBSection( IntPtr hdc, ref BITMAPINFO pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset );

    [DllImport( "gdi32.dll" )]
    private static extern IntPtr SelectObject( IntPtr hdc, IntPtr hgdiobj );

    [DllImport( "gdi32.dll" )]
    [return: MarshalAs( UnmanagedType.Bool )]
    private static extern bool DeleteObject( IntPtr hObject );

    [DllImport( "gdi32.dll" )]
    [return: MarshalAs( UnmanagedType.Bool )]
    private static extern bool GdiFlush();

    [DllImport( "gdi32.dll" )]
    [return: MarshalAs( UnmanagedType.Bool )]
    private static extern bool BitBlt( IntPtr hdcDest, int nXDest, int nYDest, int nWidth, int nHeight, IntPtr hdcSrc, int nXSrc, int nYSrc, uint dwRop );

    [DllImport( "user32.dll" )]
    private static extern int GetWindowLong( IntPtr hWnd, int nIndex );

    [DllImport( "user32.dll" )]
    private static extern int SetWindowLong( IntPtr hWnd, int nIndex, int dwNewLong );

    [DllImport( "user32.dll" )]
    private static extern IntPtr MonitorFromPoint( POINT pt, uint dwFlags );

    [DllImport( "user32.dll", CharSet = CharSet.Auto )]
    [return: MarshalAs( UnmanagedType.Bool )]
    private static extern bool GetMonitorInfo( IntPtr hMonitor, ref MONITORINFO lpmi );

    [DllImport( "user32.dll", SetLastError = true )]
    [return: MarshalAs( UnmanagedType.Bool )]
    private static extern bool SetWindowPos( IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags );

    #endregion //Win32 Interop
  }
}
