/*************************************************************************************

   Toolkit for WPF

   Copyright (C) 2007-2018 Xceed Software Inc.

   This program is provided to you under the terms of the Microsoft Public
   License (Ms-PL) as published at http://wpftoolkit.codeplex.com/license

   For more features, controls, and fast professional support,
   pick up the Plus Edition at https://xceed.com/xceed-toolkit-plus-for-wpf/

   Stay informed: follow @datagrid on Twitter or Like http://facebook.com/datagrids

  ***********************************************************************************/

using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using Xceed.Wpf.Toolkit.Core.Utilities;

namespace Xceed.Wpf.Toolkit
{
  /// <summary>Which channels a ColorCanvas edits; RGB is bytes or floats by its <see cref="ColorPickerKind"/>.</summary>
  public enum ColorInputMode
  {
    Rgb,
    Hsv
  }

  [TemplatePart( Name = PART_ColorShadingCanvas, Type = typeof( Canvas ) )]
  [TemplatePart( Name = PART_ColorShadeSelector, Type = typeof( Canvas ) )]
  [TemplatePart( Name = PART_SpectrumSlider, Type = typeof( ColorSpectrumSlider ) )]
  [TemplatePart( Name = PART_HexadecimalTextBox, Type = typeof( TextBox ) )]
  [TemplatePart( Name = PART_OriginalSwatchButton, Type = typeof( ButtonBase ) )]
  [TemplatePart( Name = PART_EyedropperButton, Type = typeof( ButtonBase ) )]
  [TemplatePart( Name = PART_CopyButton, Type = typeof( ButtonBase ) )]
  [TemplatePart( Name = PART_PasteButton, Type = typeof( ButtonBase ) )]
  [TemplatePart( Name = PART_ScRSlider, Type = typeof( Slider ) )]
  [TemplatePart( Name = PART_ScGSlider, Type = typeof( Slider ) )]
  [TemplatePart( Name = PART_ScBSlider, Type = typeof( Slider ) )]
  [TemplatePart( Name = PART_ScASlider, Type = typeof( Slider ) )]
  [TemplatePart( Name = PART_ExposureSlider, Type = typeof( Slider ) )]
  public class ColorCanvas : Control
  {
    private const string PART_ColorShadingCanvas = "PART_ColorShadingCanvas";
    private const string PART_ColorShadeSelector = "PART_ColorShadeSelector";
    private const string PART_SpectrumSlider = "PART_SpectrumSlider";
    private const string PART_HexadecimalTextBox = "PART_HexadecimalTextBox";
    private const string PART_OriginalSwatchButton = "PART_OriginalSwatchButton";
    private const string PART_EyedropperButton = "PART_EyedropperButton";
    private const string PART_CopyButton = "PART_CopyButton";
    private const string PART_PasteButton = "PART_PasteButton";
    private const string PART_ScRSlider = "PART_ScRSlider";
    private const string PART_ScGSlider = "PART_ScGSlider";
    private const string PART_ScBSlider = "PART_ScBSlider";
    private const string PART_ScASlider = "PART_ScASlider";
    private const string PART_ExposureSlider = "PART_ExposureSlider";
    private const string PART_EvMinus2Button = "PART_EvMinus2Button";
    private const string PART_EvMinus1Button = "PART_EvMinus1Button";
    private const string PART_EvResetButton = "PART_EvResetButton";
    private const string PART_EvPlus1Button = "PART_EvPlus1Button";
    private const string PART_EvPlus2Button = "PART_EvPlus2Button";

    private const string PART_RSlider = "PART_RSlider";
    private const string PART_GSlider = "PART_GSlider";
    private const string PART_BSlider = "PART_BSlider";
    private const string PART_OpacitySlider = "PART_OpacitySlider";
    private const string PART_HSlider = "PART_HSlider";
    private const string PART_SSlider = "PART_SSlider";
    private const string PART_VSlider = "PART_VSlider";

    // The hue, byte and HSV sliders, which only need wheel scrubbing from here
    private static readonly string[] WheelSliderParts =
      { PART_SpectrumSlider, PART_RSlider, PART_GSlider, PART_BSlider, PART_OpacitySlider, PART_HSlider, PART_SSlider, PART_VSlider };

    /// <summary>Which way a Ctrl-drag on the saturation/value canvas is held to</summary>
    private enum AxisLock
    {
      None,
      Horizontal,
      Vertical
    }

    #region Private Members

    private readonly TranslateTransform _colorShadeSelectorTransform = new TranslateTransform();
    private Canvas _colorShadingCanvas;
    private Canvas _colorShadeSelector;
    private ColorSpectrumSlider _spectrumSlider;
    private TextBox _hexadecimalTextBox;
    private ButtonBase _originalSwatchButton;
    private ButtonBase _eyedropperButton;
    private ButtonBase _copyButton;
    private ButtonBase _pasteButton;
    private Slider _scRSlider;
    private Slider _scGSlider;
    private Slider _scBSlider;
    private Slider _scASlider;
    private Slider _exposureSlider;
    private ButtonBase _evMinus2Button;
    private ButtonBase _evMinus1Button;
    private ButtonBase _evResetButton;
    private ButtonBase _evPlus1Button;
    private ButtonBase _evPlus2Button;
    private Slider[] _wheelSliders = Array.Empty<Slider>();

    private Point? _currentColorPosition;
    private Point _dragStartCanvasPoint;
    private Point _lastDragCanvasPoint;
    private AxisLock _axisLock;
    private bool _isDraggingCanvas;
    private bool _isDraggingSlider;

    // Kept apart from the color so Hue doesn't snap to red on black/white/gray, and exposure survives a black color
    private double _internalHue;
    private double _internalSaturation;
    private double _internalValue = 1.0;
    private double _internalExposure;

    private bool _suppressPropertyChanged;
    private bool _suppressSliderSync;
    private bool _isInternalColorUpdate;

    // What the color code box shows for SelectedColor; leaving the box with this text unchanged doesn't set the color
    private string _displayedColorCode = string.Empty;

    #endregion //Private Members

    #region Properties

    #region SelectedColor

    public static readonly DependencyProperty SelectedColorProperty = DependencyProperty.Register(
      "SelectedColor", typeof( Color? ), typeof( ColorCanvas ),
      new FrameworkPropertyMetadata( null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnSelectedColorChanged ) );

    public Color? SelectedColor
    {
      get => ( Color? )GetValue( SelectedColorProperty );
      set => SetValue( SelectedColorProperty, value );
    }

    private static void OnSelectedColorChanged( DependencyObject o, DependencyPropertyChangedEventArgs e )
    {
      if( o is ColorCanvas colorCanvas )
        colorCanvas.OnSelectedColorChanged( ( Color? )e.OldValue, ( Color? )e.NewValue );
    }

    protected virtual void OnSelectedColorChanged( Color? oldValue, Color? newValue )
    {
      UpdateColorCodeText();
      UpdateChannelValuesFromColor( newValue, updateHsvFromColor: !_isInternalColorUpdate );
      UpdateColorShadeSelectorPosition( newValue );
      UpdatePreviewBrushes();

      var args = new RoutedPropertyChangedEventArgs<Color?>( oldValue, newValue )
      {
        RoutedEvent = SelectedColorChangedEvent
      };
      RaiseEvent( args );
    }

    #endregion //SelectedColor

    #region OriginalColor

    public static readonly DependencyProperty OriginalColorProperty = DependencyProperty.Register(
      "OriginalColor", typeof( Color? ), typeof( ColorCanvas ),
      new UIPropertyMetadata( null, OnOriginalColorChanged ) );

    public Color? OriginalColor
    {
      get => ( Color? )GetValue( OriginalColorProperty );
      set => SetValue( OriginalColorProperty, value );
    }

    private static void OnOriginalColorChanged( DependencyObject o, DependencyPropertyChangedEventArgs e )
    {
      if( o is ColorCanvas canvas )
        canvas.UpdateOriginalColorBrush();
    }

    #endregion //OriginalColor

    #region Byte RGB/A

    public static readonly DependencyProperty AProperty = DependencyProperty.Register( "A", typeof( byte ), typeof( ColorCanvas ), new UIPropertyMetadata( ( byte )255, OnByteChannelChanged ) );
    public byte A
    {
      get => ( byte )GetValue( AProperty );
      set => SetValue( AProperty, value );
    }

    public static readonly DependencyProperty RProperty = DependencyProperty.Register( "R", typeof( byte ), typeof( ColorCanvas ), new UIPropertyMetadata( ( byte )0, OnByteChannelChanged ) );
    public byte R
    {
      get => ( byte )GetValue( RProperty );
      set => SetValue( RProperty, value );
    }

    public static readonly DependencyProperty GProperty = DependencyProperty.Register( "G", typeof( byte ), typeof( ColorCanvas ), new UIPropertyMetadata( ( byte )0, OnByteChannelChanged ) );
    public byte G
    {
      get => ( byte )GetValue( GProperty );
      set => SetValue( GProperty, value );
    }

    public static readonly DependencyProperty BProperty = DependencyProperty.Register( "B", typeof( byte ), typeof( ColorCanvas ), new UIPropertyMetadata( ( byte )0, OnByteChannelChanged ) );
    public byte B
    {
      get => ( byte )GetValue( BProperty );
      set => SetValue( BProperty, value );
    }

    private static void OnByteChannelChanged( DependencyObject o, DependencyPropertyChangedEventArgs e )
    {
      if( o is ColorCanvas canvas && !canvas._suppressPropertyChanged )
      {
        canvas.UpdateSelectedColorFromBytes();
      }
    }

    #endregion //Byte RGB/A

    #region Float ScRGB/A (HDR)

    public static readonly DependencyProperty ScAProperty = DependencyProperty.Register( "ScA", typeof( float ), typeof( ColorCanvas ), new UIPropertyMetadata( 1.0f, OnFloatChannelChanged, CoerceFiniteFloat ) );
    public float ScA
    {
      get => ( float )GetValue( ScAProperty );
      set => SetValue( ScAProperty, value );
    }

    public static readonly DependencyProperty ScRProperty = DependencyProperty.Register( "ScR", typeof( float ), typeof( ColorCanvas ), new UIPropertyMetadata( 0.0f, OnFloatChannelChanged, CoerceFiniteFloat ) );
    public float ScR
    {
      get => ( float )GetValue( ScRProperty );
      set => SetValue( ScRProperty, value );
    }

    public static readonly DependencyProperty ScGProperty = DependencyProperty.Register( "ScG", typeof( float ), typeof( ColorCanvas ), new UIPropertyMetadata( 0.0f, OnFloatChannelChanged, CoerceFiniteFloat ) );
    public float ScG
    {
      get => ( float )GetValue( ScGProperty );
      set => SetValue( ScGProperty, value );
    }

    public static readonly DependencyProperty ScBProperty = DependencyProperty.Register( "ScB", typeof( float ), typeof( ColorCanvas ), new UIPropertyMetadata( 0.0f, OnFloatChannelChanged, CoerceFiniteFloat ) );
    public float ScB
    {
      get => ( float )GetValue( ScBProperty );
      set => SetValue( ScBProperty, value );
    }

    // The channels are unbounded, alpha included; a value that isn't finite is refused, keeping the channel as it was
    private static object CoerceFiniteFloat( DependencyObject d, object baseValue )
    {
      return float.IsFinite( ( float )baseValue ) ? baseValue : DependencyProperty.UnsetValue;
    }

    private static void OnFloatChannelChanged( DependencyObject o, DependencyPropertyChangedEventArgs e )
    {
      if( o is ColorCanvas canvas && !canvas._suppressPropertyChanged )
      {
        canvas.UpdateSelectedColorFromFloats();
      }
    }

    #endregion //Float ScRGB/A

    #region HSV & Exposure

    public static readonly DependencyProperty HueProperty = DependencyProperty.Register( "Hue", typeof( double ), typeof( ColorCanvas ), new UIPropertyMetadata( 0.0, OnHsvPropertyChanged ) );
    public double Hue
    {
      get => ( double )GetValue( HueProperty );
      set => SetValue( HueProperty, value );
    }

    public static readonly DependencyProperty SaturationProperty = DependencyProperty.Register( "Saturation", typeof( double ), typeof( ColorCanvas ), new UIPropertyMetadata( 0.0, OnHsvPropertyChanged ) );
    public double Saturation
    {
      get => ( double )GetValue( SaturationProperty );
      set => SetValue( SaturationProperty, value );
    }

    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register( "Value", typeof( double ), typeof( ColorCanvas ), new UIPropertyMetadata( 100.0, OnHsvPropertyChanged ) );
    public double Value
    {
      get => ( double )GetValue( ValueProperty );
      set => SetValue( ValueProperty, value );
    }

    // Only the edited one is read back: the others show rounded values, which would round the color's
    private static void OnHsvPropertyChanged( DependencyObject o, DependencyPropertyChangedEventArgs e )
    {
      if( o is ColorCanvas canvas && !canvas._suppressPropertyChanged )
      {
        double value = ( double )e.NewValue;
        if( e.Property == HueProperty )
          canvas._internalHue = Math.Clamp( value, 0.0, 360.0 );
        else if( e.Property == SaturationProperty )
          canvas._internalSaturation = Math.Clamp( value / 100.0, 0.0, 1.0 );
        else
          canvas._internalValue = Math.Clamp( value / 100.0, 0.0, 1.0 );
        canvas.UpdateSelectedColorFromHsvAndExposure();
      }
    }

    /// <summary>
    /// HdrFloat only: the color's brightness in stops. Changing it scales the color by 2 to the change, keeping its hue,
    /// and any negative channels, as they were.
    /// </summary>
    public static readonly DependencyProperty ExposureProperty = DependencyProperty.Register( "Exposure", typeof( double ), typeof( ColorCanvas ),
      new UIPropertyMetadata( 0.0, OnExposureChanged, CoerceExposure ) );
    public double Exposure
    {
      get => ( double )GetValue( ExposureProperty );
      set => SetValue( ExposureProperty, value );
    }

    private static object CoerceExposure( DependencyObject d, object baseValue )
    {
      return double.IsFinite( ( double )baseValue ) ? baseValue : DependencyProperty.UnsetValue;
    }

    private static void OnExposureChanged( DependencyObject o, DependencyPropertyChangedEventArgs e )
    {
      if( o is ColorCanvas canvas && !canvas._suppressPropertyChanged )
        canvas.ChangeExposure( ( double )e.OldValue, ( double )e.NewValue );
    }

    private void ChangeExposure( double oldValue, double newValue )
    {
      // By the change, as Exposure shows _internalExposure rounded
      double delta = newValue - oldValue;
      _internalExposure += delta;
      SyncExposureSlider();
      // A Byte color has no exposure, and there's no color to scale without one
      if( Kind != ColorPickerKind.HdrFloat || SelectedColor is not Color color )
        return;

      float scale = ( float )Math.Pow( 2.0, delta );
      var scaled = Color.FromScRgb( color.ScA, color.ScR * scale, color.ScG * scale, color.ScB * scale );
      if( !float.IsFinite( scaled.ScR ) || !float.IsFinite( scaled.ScG ) || !float.IsFinite( scaled.ScB ) )
      {
        // Too bright for a float: refused
        _internalExposure -= delta;
        SyncExposureSlider();
        _suppressPropertyChanged = true;
        try
        {
          SetCurrentValue( ExposureProperty, oldValue );
        }
        finally
        {
          _suppressPropertyChanged = false;
        }
        return;
      }

      _isInternalColorUpdate = true;
      try
      {
        SelectedColor = scaled;
      }
      finally
      {
        _isInternalColorUpdate = false;
      }
    }

    #endregion //HSV & Exposure

    #region Kind & Modes

    /// <summary>What the canvas edits. Set by each usage for the value it's bound to.</summary>
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
      "Kind", typeof( ColorPickerKind ), typeof( ColorCanvas ),
      new FrameworkPropertyMetadata( ColorPickerKind.Byte, OnColorInterpretationChanged ) );

    public ColorPickerKind Kind
    {
      get => ( ColorPickerKind )GetValue( KindProperty );
      set => SetValue( KindProperty, value );
    }

    /// <summary>
    /// HdrFloat only: show and edit the linear color in sRGB (on), or show and edit its raw linear values as they are (off).
    /// </summary>
    public static readonly DependencyProperty UseSrgbPreviewProperty = DependencyProperty.Register(
      "UseSrgbPreview", typeof( bool ), typeof( ColorCanvas ),
      new FrameworkPropertyMetadata( true, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnColorInterpretationChanged ) );

    public bool UseSrgbPreview
    {
      get => ( bool )GetValue( UseSrgbPreviewProperty );
      set => SetValue( UseSrgbPreviewProperty, value );
    }

    // Neither changes the color, only how it's shown and decomposed
    private static void OnColorInterpretationChanged( DependencyObject d, DependencyPropertyChangedEventArgs e )
    {
      if( d is ColorCanvas canvas )
      {
        canvas.UpdateColorCodeText();
        canvas.UpdateChannelValuesFromColor( canvas.SelectedColor, updateHsvFromColor: true );
        canvas.UpdateColorShadeSelectorPosition( canvas.SelectedColor );
        canvas.UpdatePreviewBrushes();
        canvas.UpdateOriginalColorBrush();
      }
    }

    public static readonly DependencyProperty InputModeProperty = DependencyProperty.Register(
      "InputMode", typeof( ColorInputMode ), typeof( ColorCanvas ), new FrameworkPropertyMetadata( ColorInputMode.Rgb ) );

    public ColorInputMode InputMode
    {
      get => ( ColorInputMode )GetValue( InputModeProperty );
      set => SetValue( InputModeProperty, value );
    }

    public static readonly DependencyProperty ShowEyedropperProperty = DependencyProperty.Register(
      "ShowEyedropper", typeof( bool ), typeof( ColorCanvas ), new UIPropertyMetadata( true ) );

    public bool ShowEyedropper
    {
      get => ( bool )GetValue( ShowEyedropperProperty );
      set => SetValue( ShowEyedropperProperty, value );
    }

    public static readonly DependencyProperty UsingAlphaChannelProperty = DependencyProperty.Register(
      "UsingAlphaChannel", typeof( bool ), typeof( ColorCanvas ),
      new FrameworkPropertyMetadata( true, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnUsingAlphaChannelPropertyChanged ) );

    public bool UsingAlphaChannel
    {
      get => ( bool )GetValue( UsingAlphaChannelProperty );
      set => SetValue( UsingAlphaChannelProperty, value );
    }

    private static void OnUsingAlphaChannelPropertyChanged( DependencyObject o, DependencyPropertyChangedEventArgs e )
    {
      if( o is ColorCanvas colorCanvas )
        colorCanvas.OnUsingAlphaChannelChanged();
    }

    protected virtual void OnUsingAlphaChannelChanged()
    {
      UpdateColorCodeText();
    }

    #endregion //Kind & Modes

    #region Read-Only Preview & Live Gradient Brush Properties

    private static readonly DependencyPropertyKey IsCurrentColorHdrPropertyKey = DependencyProperty.RegisterReadOnly(
      "IsCurrentColorHdr", typeof( bool ), typeof( ColorCanvas ), new PropertyMetadata( false ) );
    public static readonly DependencyProperty IsCurrentColorHdrProperty = IsCurrentColorHdrPropertyKey.DependencyProperty;
    /// <summary>Whether an HdrFloat color has a channel outside [0, 1].</summary>
    public bool IsCurrentColorHdr
    {
      get => ( bool )GetValue( IsCurrentColorHdrProperty );
      private set => SetValue( IsCurrentColorHdrPropertyKey, value );
    }

    private static readonly DependencyPropertyKey PreviewColorBrushPropertyKey = DependencyProperty.RegisterReadOnly(
      "PreviewColorBrush", typeof( Brush ), typeof( ColorCanvas ), new PropertyMetadata( Brushes.Transparent ) );
    public static readonly DependencyProperty PreviewColorBrushProperty = PreviewColorBrushPropertyKey.DependencyProperty;
    /// <summary>The selected color as its swatch shows it (see <see cref="ColorUtilities.ToPreviewColor"/>).</summary>
    public Brush PreviewColorBrush
    {
      get => ( Brush )GetValue( PreviewColorBrushProperty );
      private set => SetValue( PreviewColorBrushPropertyKey, value );
    }

    private static readonly DependencyPropertyKey TonemappedColorBrushPropertyKey = DependencyProperty.RegisterReadOnly(
      "TonemappedColorBrush", typeof( Brush ), typeof( ColorCanvas ), new PropertyMetadata( null ) );
    public static readonly DependencyProperty TonemappedColorBrushProperty = TonemappedColorBrushPropertyKey.DependencyProperty;
    /// <summary>
    /// HdrFloat only: the selected color through <see cref="ColorUtilities.HdrTonemapper"/>, as the viewport shows a lit
    /// scene color. Null without a tonemapper.
    /// </summary>
    public Brush TonemappedColorBrush
    {
      get => ( Brush )GetValue( TonemappedColorBrushProperty );
      private set => SetValue( TonemappedColorBrushPropertyKey, value );
    }

    private static readonly DependencyPropertyKey OriginalColorBrushPropertyKey = DependencyProperty.RegisterReadOnly(
      "OriginalColorBrush", typeof( Brush ), typeof( ColorCanvas ), new PropertyMetadata( Brushes.Transparent ) );
    public static readonly DependencyProperty OriginalColorBrushProperty = OriginalColorBrushPropertyKey.DependencyProperty;
    public Brush OriginalColorBrush
    {
      get => ( Brush )GetValue( OriginalColorBrushProperty );
      private set => SetValue( OriginalColorBrushPropertyKey, value );
    }

    private static readonly DependencyPropertyKey RSliderBrushPropertyKey = DependencyProperty.RegisterReadOnly(
      "RSliderBrush", typeof( Brush ), typeof( ColorCanvas ), new PropertyMetadata( Brushes.Red ) );
    public static readonly DependencyProperty RSliderBrushProperty = RSliderBrushPropertyKey.DependencyProperty;
    public Brush RSliderBrush
    {
      get => ( Brush )GetValue( RSliderBrushProperty );
      private set => SetValue( RSliderBrushPropertyKey, value );
    }

    private static readonly DependencyPropertyKey GSliderBrushPropertyKey = DependencyProperty.RegisterReadOnly(
      "GSliderBrush", typeof( Brush ), typeof( ColorCanvas ), new PropertyMetadata( Brushes.Lime ) );
    public static readonly DependencyProperty GSliderBrushProperty = GSliderBrushPropertyKey.DependencyProperty;
    public Brush GSliderBrush
    {
      get => ( Brush )GetValue( GSliderBrushProperty );
      private set => SetValue( GSliderBrushPropertyKey, value );
    }

    private static readonly DependencyPropertyKey BSliderBrushPropertyKey = DependencyProperty.RegisterReadOnly(
      "BSliderBrush", typeof( Brush ), typeof( ColorCanvas ), new PropertyMetadata( Brushes.Blue ) );
    public static readonly DependencyProperty BSliderBrushProperty = BSliderBrushPropertyKey.DependencyProperty;
    public Brush BSliderBrush
    {
      get => ( Brush )GetValue( BSliderBrushProperty );
      private set => SetValue( BSliderBrushPropertyKey, value );
    }

    private static readonly DependencyPropertyKey ASliderBrushPropertyKey = DependencyProperty.RegisterReadOnly(
      "ASliderBrush", typeof( Brush ), typeof( ColorCanvas ), new PropertyMetadata( Brushes.White ) );
    public static readonly DependencyProperty ASliderBrushProperty = ASliderBrushPropertyKey.DependencyProperty;
    public Brush ASliderBrush
    {
      get => ( Brush )GetValue( ASliderBrushProperty );
      private set => SetValue( ASliderBrushPropertyKey, value );
    }

    private static readonly DependencyPropertyKey HSliderBrushPropertyKey = DependencyProperty.RegisterReadOnly(
      "HSliderBrush", typeof( Brush ), typeof( ColorCanvas ), new PropertyMetadata( null ) );
    public static readonly DependencyProperty HSliderBrushProperty = HSliderBrushPropertyKey.DependencyProperty;
    public Brush HSliderBrush
    {
      get => ( Brush )GetValue( HSliderBrushProperty );
      private set => SetValue( HSliderBrushPropertyKey, value );
    }

    private static readonly DependencyPropertyKey SSliderBrushPropertyKey = DependencyProperty.RegisterReadOnly(
      "SSliderBrush", typeof( Brush ), typeof( ColorCanvas ), new PropertyMetadata( Brushes.White ) );
    public static readonly DependencyProperty SSliderBrushProperty = SSliderBrushPropertyKey.DependencyProperty;
    public Brush SSliderBrush
    {
      get => ( Brush )GetValue( SSliderBrushProperty );
      private set => SetValue( SSliderBrushPropertyKey, value );
    }

    private static readonly DependencyPropertyKey VSliderBrushPropertyKey = DependencyProperty.RegisterReadOnly(
      "VSliderBrush", typeof( Brush ), typeof( ColorCanvas ), new PropertyMetadata( Brushes.White ) );
    public static readonly DependencyProperty VSliderBrushProperty = VSliderBrushPropertyKey.DependencyProperty;
    public Brush VSliderBrush
    {
      get => ( Brush )GetValue( VSliderBrushProperty );
      private set => SetValue( VSliderBrushPropertyKey, value );
    }

    private static readonly DependencyPropertyKey CheckerBrushPropertyKey = DependencyProperty.RegisterReadOnly(
      "CheckerBrush", typeof( Brush ), typeof( ColorCanvas ), new PropertyMetadata( null ) );
    public static readonly DependencyProperty CheckerBrushProperty = CheckerBrushPropertyKey.DependencyProperty;
    public Brush CheckerBrush
    {
      get => ( Brush )GetValue( CheckerBrushProperty );
      private set => SetValue( CheckerBrushPropertyKey, value );
    }

    #endregion //Read-Only Preview & Live Gradient Brush Properties

    #region Themeable Brush Properties

    // Inherited, and shared with ColorPicker (AddOwner), so a picker's brushes reach the canvas in its drop-down

    public static readonly DependencyProperty ControlBackgroundProperty = RegisterThemeBrush( "ControlBackground", Color.FromRgb( 0xFF, 0xFF, 0xFF ) );
    public Brush ControlBackground
    {
      get => ( Brush )GetValue( ControlBackgroundProperty );
      set => SetValue( ControlBackgroundProperty, value );
    }

    public static readonly DependencyProperty ControlHoverBackgroundProperty = RegisterThemeBrush( "ControlHoverBackground", Color.FromRgb( 0xE9, 0xED, 0xF2 ) );
    public Brush ControlHoverBackground
    {
      get => ( Brush )GetValue( ControlHoverBackgroundProperty );
      set => SetValue( ControlHoverBackgroundProperty, value );
    }

    public static readonly DependencyProperty ControlPressedBackgroundProperty = RegisterThemeBrush( "ControlPressedBackground", Color.FromRgb( 0xDC, 0xE4, 0xEC ) );
    public Brush ControlPressedBackground
    {
      get => ( Brush )GetValue( ControlPressedBackgroundProperty );
      set => SetValue( ControlPressedBackgroundProperty, value );
    }

    public static readonly DependencyProperty ControlBorderBrushProperty = RegisterThemeBrush( "ControlBorderBrush", Color.FromRgb( 0xB8, 0xC0, 0xC8 ) );
    public Brush ControlBorderBrush
    {
      get => ( Brush )GetValue( ControlBorderBrushProperty );
      set => SetValue( ControlBorderBrushProperty, value );
    }

    public static readonly DependencyProperty AccentBrushProperty = RegisterThemeBrush( "AccentBrush", Color.FromRgb( 0x00, 0x78, 0xD4 ) );
    public Brush AccentBrush
    {
      get => ( Brush )GetValue( AccentBrushProperty );
      set => SetValue( AccentBrushProperty, value );
    }

    public static readonly DependencyProperty SecondaryForegroundProperty = RegisterThemeBrush( "SecondaryForeground", Color.FromRgb( 0x5C, 0x60, 0x66 ) );
    public Brush SecondaryForeground
    {
      get => ( Brush )GetValue( SecondaryForegroundProperty );
      set => SetValue( SecondaryForegroundProperty, value );
    }

    public static readonly DependencyProperty CheckerLightBrushProperty = RegisterThemeBrush( "CheckerLightBrush", Colors.White, OnCheckerColorsChanged );
    public Brush CheckerLightBrush
    {
      get => ( Brush )GetValue( CheckerLightBrushProperty );
      set => SetValue( CheckerLightBrushProperty, value );
    }

    public static readonly DependencyProperty CheckerDarkBrushProperty = RegisterThemeBrush( "CheckerDarkBrush", Color.FromRgb( 0xCC, 0xCC, 0xCC ), OnCheckerColorsChanged );
    public Brush CheckerDarkBrush
    {
      get => ( Brush )GetValue( CheckerDarkBrushProperty );
      set => SetValue( CheckerDarkBrushProperty, value );
    }

    // Attached, as WPF only reliably inherits those through elements without the property (here, the drop-down's Popup)
    private static DependencyProperty RegisterThemeBrush( string name, Color defaultColor, PropertyChangedCallback changed = null )
    {
      var brush = new SolidColorBrush( defaultColor );
      brush.Freeze();
      return DependencyProperty.RegisterAttached( name, typeof( Brush ), typeof( ColorCanvas ),
        new FrameworkPropertyMetadata( brush, FrameworkPropertyMetadataOptions.Inherits, changed ) );
    }

    private static void OnCheckerColorsChanged( DependencyObject d, DependencyPropertyChangedEventArgs e )
    {
      if( d is ColorCanvas canvas )
        canvas.RebuildCheckerBrush();
    }

    #endregion //Themeable Brush Properties

    #endregion //Properties

    #region Constructors

    static ColorCanvas()
    {
      DefaultStyleKeyProperty.OverrideMetadata( typeof( ColorCanvas ), new FrameworkPropertyMetadata( typeof( ColorCanvas ) ) );
    }

    public ColorCanvas()
    {
      HSliderBrush = ColorUtilities.CreateHsvSpectrumBrush( vertical: false );
      RebuildCheckerBrush();

      AddHandler( Thumb.DragStartedEvent, new DragStartedEventHandler( OnChildSliderDragStarted ) );
      AddHandler( Thumb.DragCompletedEvent, new DragCompletedEventHandler( OnChildSliderDragCompleted ) );
    }

    #endregion //Constructors

    #region Base Class Overrides

    public override void OnApplyTemplate()
    {
      base.OnApplyTemplate();

      UnhookTemplateParts();

      _colorShadingCanvas = GetTemplateChild( PART_ColorShadingCanvas ) as Canvas;
      if( _colorShadingCanvas != null )
      {
        _colorShadingCanvas.MouseLeftButtonDown += ColorShadingCanvas_MouseLeftButtonDown;
        _colorShadingCanvas.MouseLeftButtonUp += ColorShadingCanvas_MouseLeftButtonUp;
        _colorShadingCanvas.MouseMove += ColorShadingCanvas_MouseMove;
        _colorShadingCanvas.LostMouseCapture += ColorShadingCanvas_LostMouseCapture;
        _colorShadingCanvas.SizeChanged += ColorShadingCanvas_SizeChanged;
        _colorShadingCanvas.KeyDown += ColorShadingCanvas_KeyDown;
      }

      _colorShadeSelector = GetTemplateChild( PART_ColorShadeSelector ) as Canvas;
      if( _colorShadeSelector != null )
        _colorShadeSelector.RenderTransform = _colorShadeSelectorTransform;

      _spectrumSlider = GetTemplateChild( PART_SpectrumSlider ) as ColorSpectrumSlider;
      if( _spectrumSlider != null )
        _spectrumSlider.ValueChanged += SpectrumSlider_ValueChanged;

      _hexadecimalTextBox = GetTemplateChild( PART_HexadecimalTextBox ) as TextBox;
      if( _hexadecimalTextBox != null )
        _hexadecimalTextBox.LostFocus += HexadecimalTextBox_LostFocus;

      _originalSwatchButton = GetTemplateChild( PART_OriginalSwatchButton ) as ButtonBase;
      if( _originalSwatchButton != null )
        _originalSwatchButton.Click += OriginalSwatchButton_Click;

      _eyedropperButton = GetTemplateChild( PART_EyedropperButton ) as ButtonBase;
      if( _eyedropperButton != null )
        _eyedropperButton.Click += EyedropperButton_Click;

      _copyButton = GetTemplateChild( PART_CopyButton ) as ButtonBase;
      if( _copyButton != null )
        _copyButton.Click += CopyButton_Click;

      _pasteButton = GetTemplateChild( PART_PasteButton ) as ButtonBase;
      if( _pasteButton != null )
        _pasteButton.Click += PasteButton_Click;

      _scRSlider = GetTemplateChild( PART_ScRSlider ) as Slider;
      _scGSlider = GetTemplateChild( PART_ScGSlider ) as Slider;
      _scBSlider = GetTemplateChild( PART_ScBSlider ) as Slider;
      _scASlider = GetTemplateChild( PART_ScASlider ) as Slider;
      _exposureSlider = GetTemplateChild( PART_ExposureSlider ) as Slider;

      HookSlider( _scRSlider, FloatSlider_ValueChanged );
      HookSlider( _scGSlider, FloatSlider_ValueChanged );
      HookSlider( _scBSlider, FloatSlider_ValueChanged );
      HookSlider( _scASlider, FloatSlider_ValueChanged );
      HookSlider( _exposureSlider, ExposureSlider_ValueChanged );

      _evMinus2Button = GetTemplateChild( PART_EvMinus2Button ) as ButtonBase;
      _evMinus1Button = GetTemplateChild( PART_EvMinus1Button ) as ButtonBase;
      _evResetButton = GetTemplateChild( PART_EvResetButton ) as ButtonBase;
      _evPlus1Button = GetTemplateChild( PART_EvPlus1Button ) as ButtonBase;
      _evPlus2Button = GetTemplateChild( PART_EvPlus2Button ) as ButtonBase;

      if( _evMinus2Button != null ) _evMinus2Button.Click += EvMinus2_Click;
      if( _evMinus1Button != null ) _evMinus1Button.Click += EvMinus1_Click;
      if( _evResetButton != null ) _evResetButton.Click += EvReset_Click;
      if( _evPlus1Button != null ) _evPlus1Button.Click += EvPlus1_Click;
      if( _evPlus2Button != null ) _evPlus2Button.Click += EvPlus2_Click;

      // Wheel scrubbing on the byte and HSV sliders
      _wheelSliders = Array.ConvertAll( WheelSliderParts, part => GetTemplateChild( part ) as Slider );
      foreach( var slider in _wheelSliders )
      {
        if( slider != null )
          slider.PreviewMouseWheel += Slider_PreviewMouseWheel;
      }

      UpdateChannelValuesFromColor( SelectedColor, updateHsvFromColor: true );
      UpdateColorShadeSelectorPosition( SelectedColor );
      UpdatePreviewBrushes();
      UpdateOriginalColorBrush();
      UpdateColorCodeText();
    }

    private void UnhookTemplateParts()
    {
      if( _colorShadingCanvas != null )
      {
        _colorShadingCanvas.MouseLeftButtonDown -= ColorShadingCanvas_MouseLeftButtonDown;
        _colorShadingCanvas.MouseLeftButtonUp -= ColorShadingCanvas_MouseLeftButtonUp;
        _colorShadingCanvas.MouseMove -= ColorShadingCanvas_MouseMove;
        _colorShadingCanvas.LostMouseCapture -= ColorShadingCanvas_LostMouseCapture;
        _colorShadingCanvas.SizeChanged -= ColorShadingCanvas_SizeChanged;
        _colorShadingCanvas.KeyDown -= ColorShadingCanvas_KeyDown;
      }

      if( _spectrumSlider != null )
        _spectrumSlider.ValueChanged -= SpectrumSlider_ValueChanged;
      if( _hexadecimalTextBox != null )
        _hexadecimalTextBox.LostFocus -= HexadecimalTextBox_LostFocus;
      if( _originalSwatchButton != null )
        _originalSwatchButton.Click -= OriginalSwatchButton_Click;
      if( _eyedropperButton != null )
        _eyedropperButton.Click -= EyedropperButton_Click;
      if( _copyButton != null )
        _copyButton.Click -= CopyButton_Click;
      if( _pasteButton != null )
        _pasteButton.Click -= PasteButton_Click;

      UnhookSlider( _scRSlider, FloatSlider_ValueChanged );
      UnhookSlider( _scGSlider, FloatSlider_ValueChanged );
      UnhookSlider( _scBSlider, FloatSlider_ValueChanged );
      UnhookSlider( _scASlider, FloatSlider_ValueChanged );
      UnhookSlider( _exposureSlider, ExposureSlider_ValueChanged );

      if( _evMinus2Button != null ) _evMinus2Button.Click -= EvMinus2_Click;
      if( _evMinus1Button != null ) _evMinus1Button.Click -= EvMinus1_Click;
      if( _evResetButton != null ) _evResetButton.Click -= EvReset_Click;
      if( _evPlus1Button != null ) _evPlus1Button.Click -= EvPlus1_Click;
      if( _evPlus2Button != null ) _evPlus2Button.Click -= EvPlus2_Click;

      foreach( var slider in _wheelSliders )
      {
        if( slider != null )
          slider.PreviewMouseWheel -= Slider_PreviewMouseWheel;
      }
    }

    private void HookSlider( Slider slider, RoutedPropertyChangedEventHandler<double> handler )
    {
      if( slider == null ) return;
      slider.ValueChanged += handler;
      slider.PreviewMouseWheel += Slider_PreviewMouseWheel;
    }

    private void UnhookSlider( Slider slider, RoutedPropertyChangedEventHandler<double> handler )
    {
      if( slider == null ) return;
      slider.ValueChanged -= handler;
      slider.PreviewMouseWheel -= Slider_PreviewMouseWheel;
    }

    protected override void OnKeyDown( KeyEventArgs e )
    {
      base.OnKeyDown( e );

      if( e.Key == Key.Enter && _hexadecimalTextBox != null && ReferenceEquals( e.OriginalSource, _hexadecimalTextBox ) )
      {
        CommitColorCodeText();
        e.Handled = true;
      }
    }

    #endregion //Base Class Overrides

    #region Event Handlers

    private void Slider_PreviewMouseWheel( object sender, MouseWheelEventArgs e )
    {
      if( sender is not Slider slider || !slider.IsEnabled )
        return;

      double step = slider.SmallChange > 0 ? slider.SmallChange : ( slider.Maximum - slider.Minimum ) / 100.0;
      if( Keyboard.Modifiers.HasFlag( ModifierKeys.Shift ) )
        step *= 0.2;
      else if( Keyboard.Modifiers.HasFlag( ModifierKeys.Control ) )
        step *= 5.0;

      slider.Value = Math.Clamp( slider.Value + ( e.Delta > 0 ? step : -step ), slider.Minimum, slider.Maximum );
      e.Handled = true;
    }

    // While a slider is dragged, the float sliders keep their range so the thumb stays under the pointer
    private void OnChildSliderDragStarted( object sender, DragStartedEventArgs e )
    {
      _isDraggingSlider = true;
    }

    private void OnChildSliderDragCompleted( object sender, DragCompletedEventArgs e )
    {
      _isDraggingSlider = false;
      SyncFloatSliders();
    }

    private void ColorShadingCanvas_MouseLeftButtonDown( object sender, MouseButtonEventArgs e )
    {
      _colorShadingCanvas.Focus();
      Point p = e.GetPosition( _colorShadingCanvas );
      _dragStartCanvasPoint = p;
      _lastDragCanvasPoint = p;
      _axisLock = AxisLock.None;
      _isDraggingCanvas = true;

      UpdateColorShadeSelectorPositionAndCalculateColor( p, calculateColor: true );
      _colorShadingCanvas.CaptureMouse();
      e.Handled = true;
    }

    private void ColorShadingCanvas_MouseLeftButtonUp( object sender, MouseButtonEventArgs e )
    {
      if( _isDraggingCanvas )
        _colorShadingCanvas.ReleaseMouseCapture();
    }

    // Ends the drag however the capture goes: the button released, or taken by another window
    private void ColorShadingCanvas_LostMouseCapture( object sender, MouseEventArgs e )
    {
      _isDraggingCanvas = false;
      _axisLock = AxisLock.None;
    }

    private void ColorShadingCanvas_MouseMove( object sender, MouseEventArgs e )
    {
      if( !_isDraggingCanvas || e.LeftButton != MouseButtonState.Pressed )
        return;

      Point rawP = e.GetPosition( _colorShadingCanvas );
      Point effectiveP = rawP;

      if( Keyboard.Modifiers.HasFlag( ModifierKeys.Shift ) && _currentColorPosition.HasValue )
      {
        // Fine precision mode: 0.2x sensitivity relative to pointer delta
        double w = Math.Max( 1.0, _colorShadingCanvas.ActualWidth );
        double h = Math.Max( 1.0, _colorShadingCanvas.ActualHeight );
        double dx = ( rawP.X - _lastDragCanvasPoint.X ) * 0.2;
        double dy = ( rawP.Y - _lastDragCanvasPoint.Y ) * 0.2;
        effectiveP = new Point(
          _currentColorPosition.Value.X * w + dx,
          _currentColorPosition.Value.Y * h + dy );
      }
      else if( Keyboard.Modifiers.HasFlag( ModifierKeys.Control ) )
      {
        // Axis lock along whichever direction moved further from drag start
        double dx = Math.Abs( rawP.X - _dragStartCanvasPoint.X );
        double dy = Math.Abs( rawP.Y - _dragStartCanvasPoint.Y );
        if( _axisLock == AxisLock.None && ( dx > 4 || dy > 4 ) )
          _axisLock = dx >= dy ? AxisLock.Horizontal : AxisLock.Vertical;

        if( _axisLock == AxisLock.Horizontal )
          effectiveP.Y = _dragStartCanvasPoint.Y;
        else if( _axisLock == AxisLock.Vertical )
          effectiveP.X = _dragStartCanvasPoint.X;
      }
      else
      {
        _axisLock = AxisLock.None;
      }

      _lastDragCanvasPoint = rawP;
      UpdateColorShadeSelectorPositionAndCalculateColor( effectiveP, calculateColor: true );
    }

    private void ColorShadingCanvas_KeyDown( object sender, KeyEventArgs e )
    {
      double step = Keyboard.Modifiers.HasFlag( ModifierKeys.Shift ) ? 0.005 : 0.025;
      double s = _internalSaturation;
      double v = _internalValue;

      switch( e.Key )
      {
        case Key.Left: s = Math.Clamp( s - step, 0.0, 1.0 ); break;
        case Key.Right: s = Math.Clamp( s + step, 0.0, 1.0 ); break;
        case Key.Up: v = Math.Clamp( v + step, 0.0, 1.0 ); break;
        case Key.Down: v = Math.Clamp( v - step, 0.0, 1.0 ); break;
        default: return;
      }

      _internalSaturation = s;
      _internalValue = v;
      UpdateSelectedColorFromHsvAndExposure();
      e.Handled = true;
    }

    private void ColorShadingCanvas_SizeChanged( object sender, SizeChangedEventArgs e )
    {
      if( _currentColorPosition.HasValue )
      {
        Point newPoint = new Point(
          _currentColorPosition.Value.X * e.NewSize.Width,
          _currentColorPosition.Value.Y * e.NewSize.Height );

        UpdateColorShadeSelectorPositionAndCalculateColor( newPoint, calculateColor: false );
      }
    }

    private void SpectrumSlider_ValueChanged( object sender, RoutedPropertyChangedEventArgs<double> e )
    {
      if( _suppressSliderSync || _suppressPropertyChanged )
        return;

      _internalHue = Math.Clamp( 360.0 - _spectrumSlider.Value, 0.0, 360.0 );
      UpdateSelectedColorFromHsvAndExposure();
    }

    private void FloatSlider_ValueChanged( object sender, RoutedPropertyChangedEventArgs<double> e )
    {
      if( _suppressSliderSync || _suppressPropertyChanged )
        return;

      float val = ( float )e.NewValue;
      if( ReferenceEquals( sender, _scRSlider ) ) ScR = val;
      else if( ReferenceEquals( sender, _scGSlider ) ) ScG = val;
      else if( ReferenceEquals( sender, _scBSlider ) ) ScB = val;
      else if( ReferenceEquals( sender, _scASlider ) ) ScA = val;
    }

    private void ExposureSlider_ValueChanged( object sender, RoutedPropertyChangedEventArgs<double> e )
    {
      if( _suppressSliderSync || _suppressPropertyChanged )
        return;

      Exposure = Math.Round( e.NewValue, 3 );
    }

    private void EvMinus2_Click( object sender, RoutedEventArgs e ) => Exposure = Math.Round( Exposure - 2.0, 3 );
    private void EvMinus1_Click( object sender, RoutedEventArgs e ) => Exposure = Math.Round( Exposure - 1.0, 3 );
    private void EvPlus1_Click( object sender, RoutedEventArgs e ) => Exposure = Math.Round( Exposure + 1.0, 3 );
    private void EvPlus2_Click( object sender, RoutedEventArgs e ) => Exposure = Math.Round( Exposure + 2.0, 3 );
    private void EvReset_Click( object sender, RoutedEventArgs e ) => Exposure = 0.0;

    private void HexadecimalTextBox_LostFocus( object sender, RoutedEventArgs e )
    {
      CommitColorCodeText();
    }

    private void OriginalSwatchButton_Click( object sender, RoutedEventArgs e )
    {
      if( OriginalColor.HasValue )
        SelectedColor = OriginalColor;
    }

    private void EyedropperButton_Click( object sender, RoutedEventArgs e )
    {
      RaiseEvent( new RoutedEventArgs( EyedropperRequestedEvent, this ) );
    }

    /// <summary>
    /// Sets the color to a color picked from the screen, keeping the current alpha. The color shows as the pixel did:
    /// for HdrFloat, it's the pixel's linear color, or with UseSrgbPreview off, its values unconverted.
    /// </summary>
    internal void ApplyPickedScreenColor( Color picked )
    {
      Color? current = SelectedColor;
      if( Kind == ColorPickerKind.HdrFloat )
      {
        float alpha = UsingAlphaChannel && current.HasValue ? current.Value.ScA : 1f;
        SelectedColor = UseSrgbPreview
          ? Color.FromScRgb( alpha, picked.ScR, picked.ScG, picked.ScB )
          : Color.FromScRgb( alpha, picked.R / 255f, picked.G / 255f, picked.B / 255f );
      }
      else
      {
        byte alpha = UsingAlphaChannel && current.HasValue ? current.Value.A : ( byte )255;
        SelectedColor = Color.FromArgb( alpha, picked.R, picked.G, picked.B );
      }
    }

    private void CopyButton_Click( object sender, RoutedEventArgs e )
    {
      if( !SelectedColor.HasValue )
        return;

      try
      {
        Clipboard.SetText( ColorUtilities.FormatColorCode( SelectedColor.Value, Kind, UsingAlphaChannel ) );
      }
      catch( ExternalException )
      {
        // Another process has the clipboard open; nothing is copied, as when any copy fails that way
      }
    }

    private void PasteButton_Click( object sender, RoutedEventArgs e )
    {
      string clip;
      try
      {
        if( !Clipboard.ContainsText() )
          return;
        clip = Clipboard.GetText();
      }
      catch( ExternalException )
      {
        // Another process has the clipboard open; nothing is pasted
        return;
      }

      if( ColorUtilities.TryParseColor( clip, Kind, UsingAlphaChannel, out var parsed ) )
        SelectedColor = parsed;
    }

    #endregion //Event Handlers

    #region Events

    public static readonly RoutedEvent SelectedColorChangedEvent = EventManager.RegisterRoutedEvent(
      "SelectedColorChanged", RoutingStrategy.Bubble, typeof( RoutedPropertyChangedEventHandler<Color?> ), typeof( ColorCanvas ) );
    public event RoutedPropertyChangedEventHandler<Color?> SelectedColorChanged
    {
      add => AddHandler( SelectedColorChangedEvent, value );
      remove => RemoveHandler( SelectedColorChangedEvent, value );
    }

    /// <summary>The eyedropper button was clicked. The ColorPicker the canvas is in does the picking, with its drop-down closed.</summary>
    public static readonly RoutedEvent EyedropperRequestedEvent = EventManager.RegisterRoutedEvent(
      "EyedropperRequested", RoutingStrategy.Bubble, typeof( RoutedEventHandler ), typeof( ColorCanvas ) );
    public event RoutedEventHandler EyedropperRequested
    {
      add => AddHandler( EyedropperRequestedEvent, value );
      remove => RemoveHandler( EyedropperRequestedEvent, value );
    }

    #endregion //Events

    #region Methods

    // The channel edits below change the color, and with none, as the template's controls for them are disabled, do nothing

    private void UpdateSelectedColorFromBytes()
    {
      if( SelectedColor.HasValue )
        SelectedColor = ColorUtilities.ToKind( Color.FromArgb( A, R, G, B ), Kind, UsingAlphaChannel );
    }

    private void UpdateSelectedColorFromFloats()
    {
      if( SelectedColor.HasValue )
        SelectedColor = ColorUtilities.ToKind( Color.FromScRgb( ScA, ScR, ScG, ScB ), Kind, UsingAlphaChannel );
    }

    private void UpdateSelectedColorFromHsvAndExposure()
    {
      if( !SelectedColor.HasValue )
        return;

      Color composed = ColorUtilities.ComposeColor(
        _internalHue,
        _internalSaturation,
        _internalValue,
        _internalExposure,
        UsingAlphaChannel ? ScA : 1.0f,
        Kind,
        UseSrgbPreview );

      _isInternalColorUpdate = true;
      try
      {
        SelectedColor = composed;
      }
      finally
      {
        _isInternalColorUpdate = false;
      }
    }

    private void UpdateChannelValuesFromColor( Color? color, bool updateHsvFromColor )
    {
      if( !color.HasValue )
      {
        IsCurrentColorHdr = false;
        return;
      }

      Color c = color.Value;
      _suppressPropertyChanged = true;
      try
      {
        A = c.A;
        R = c.R;
        G = c.G;
        B = c.B;

        ScA = c.ScA;
        ScR = c.ScR;
        ScG = c.ScG;
        ScB = c.ScB;

        if( updateHsvFromColor )
        {
          var (h, s, v, ev, hasHue, hasSat) = ColorUtilities.DecomposeColor( c, Kind, UseSrgbPreview );
          if( hasHue )
            _internalHue = h;
          if( hasSat )
            _internalSaturation = s;
          _internalValue = v;
          _internalExposure = ev;
        }

        Hue = Math.Round( _internalHue, 1 );
        Saturation = Math.Round( _internalSaturation * 100.0, 1 );
        Value = Math.Round( _internalValue * 100.0, 1 );
        Exposure = Math.Round( _internalExposure, 3 );
        IsCurrentColorHdr = Kind == ColorPickerKind.HdrFloat && ColorUtilities.IsHdrColor( c );

        SyncFloatSliders();
        SyncExposureSlider();
      }
      finally
      {
        _suppressPropertyChanged = false;
      }
    }

    /// <summary>
    /// Puts the float sliders at the channels' values, over ranges of whole numbers, from [0, 1] up, that hold the color
    /// channels, and alpha. The ranges are kept as they are while a slider is dragged.
    /// </summary>
    private void SyncFloatSliders()
    {
      _suppressSliderSync = true;
      try
      {
        double sliderMin = _scRSlider?.Minimum ?? 0.0;
        double sliderMax = _scRSlider?.Maximum ?? 1.0;
        double alphaMin = _scASlider?.Minimum ?? 0.0;
        double alphaMax = _scASlider?.Maximum ?? 1.0;
        if( !_isDraggingSlider )
        {
          sliderMax = Math.Max( 1.0, Math.Ceiling( Math.Max( ScR, Math.Max( ScG, ScB ) ) ) );
          sliderMin = Math.Min( 0.0, Math.Floor( Math.Min( ScR, Math.Min( ScG, ScB ) ) ) );
          alphaMax = Math.Max( 1.0, Math.Ceiling( ScA ) );
          alphaMin = Math.Min( 0.0, Math.Floor( ScA ) );
        }

        SyncSingleFloatSlider( _scRSlider, ScR, sliderMin, sliderMax );
        SyncSingleFloatSlider( _scGSlider, ScG, sliderMin, sliderMax );
        SyncSingleFloatSlider( _scBSlider, ScB, sliderMin, sliderMax );
        SyncSingleFloatSlider( _scASlider, ScA, alphaMin, alphaMax );
      }
      finally
      {
        _suppressSliderSync = false;
      }
    }

    private static void SyncSingleFloatSlider( Slider slider, float value, double min, double max )
    {
      if( slider == null )
        return;

      if( slider.Minimum != min ) slider.Minimum = min;
      if( slider.Maximum != max ) slider.Maximum = max;
      slider.Value = Math.Clamp( value, min, max );
    }

    private void SyncExposureSlider()
    {
      if( _exposureSlider == null )
        return;

      _suppressSliderSync = true;
      try
      {
        double min = Math.Min( -4.0, Math.Floor( _internalExposure ) );
        double max = Math.Max( 8.0, Math.Ceiling( _internalExposure ) );
        if( _exposureSlider.Minimum != min ) _exposureSlider.Minimum = min;
        if( _exposureSlider.Maximum != max ) _exposureSlider.Maximum = max;
        _exposureSlider.Value = Math.Clamp( _internalExposure, min, max );
      }
      finally
      {
        _suppressSliderSync = false;
      }
    }

    private void UpdateColorShadeSelectorPositionAndCalculateColor( Point p, bool calculateColor )
    {
      if( _colorShadingCanvas == null || _colorShadeSelector == null )
        return;

      double w = _colorShadingCanvas.ActualWidth;
      double h = _colorShadingCanvas.ActualHeight;
      if( w <= 0 || h <= 0 )
        return;

      p.X = Math.Clamp( p.X, 0.0, w );
      p.Y = Math.Clamp( p.Y, 0.0, h );

      _colorShadeSelectorTransform.X = p.X - ( _colorShadeSelector.Width / 2.0 );
      _colorShadeSelectorTransform.Y = p.Y - ( _colorShadeSelector.Height / 2.0 );

      Point normalized = new Point( p.X / w, p.Y / h );
      _currentColorPosition = normalized;

      if( calculateColor )
      {
        _internalSaturation = normalized.X;
        _internalValue = 1.0 - normalized.Y;
        UpdateSelectedColorFromHsvAndExposure();
      }
    }

    private void UpdateColorShadeSelectorPosition( Color? color )
    {
      if( _spectrumSlider == null || _colorShadingCanvas == null || !color.HasValue )
        return;

      _suppressSliderSync = true;
      try
      {
        _spectrumSlider.Value = Math.Clamp( 360.0 - _internalHue, 0.0, 360.0 );
      }
      finally
      {
        _suppressSliderSync = false;
      }

      Point p = new Point( _internalSaturation, 1.0 - _internalValue );
      _currentColorPosition = p;

      double halfW = _colorShadeSelector != null ? _colorShadeSelector.Width / 2.0 : 5.0;
      double halfH = _colorShadeSelector != null ? _colorShadeSelector.Height / 2.0 : 5.0;
      _colorShadeSelectorTransform.X = ( p.X * _colorShadingCanvas.ActualWidth ) - halfW;
      _colorShadeSelectorTransform.Y = ( p.Y * _colorShadingCanvas.ActualHeight ) - halfH;
    }

    private void UpdatePreviewBrushes()
    {
      if( !SelectedColor.HasValue )
      {
        PreviewColorBrush = Brushes.Transparent;
        TonemappedColorBrush = null;
        return;
      }

      Color c = SelectedColor.Value;
      Color display = ColorUtilities.ToPreviewColor( c, Kind, UseSrgbPreview );
      PreviewColorBrush = CreateFrozenBrush( display );
      TonemappedColorBrush = Kind == ColorPickerKind.HdrFloat && ColorUtilities.HdrTonemapper is { } tonemap
        ? CreateFrozenBrush( tonemap( c ) )
        : null;

      // Live RGB channel gradients based on current displayed color
      byte r = display.R;
      byte g = display.G;
      byte b = display.B;

      RSliderBrush = CreateHorizontalGradient( Color.FromRgb( 0, g, b ), Color.FromRgb( 255, g, b ) );
      GSliderBrush = CreateHorizontalGradient( Color.FromRgb( r, 0, b ), Color.FromRgb( r, 255, b ) );
      BSliderBrush = CreateHorizontalGradient( Color.FromRgb( r, g, 0 ), Color.FromRgb( r, g, 255 ) );
      ASliderBrush = CreateHorizontalGradient( Color.FromArgb( 0, r, g, b ), Color.FromArgb( 255, r, g, b ) );

      // Live HSV channel gradients
      SSliderBrush = CreateHorizontalGradient(
        ColorUtilities.ConvertHsvToRgb( _internalHue, 0.0, _internalValue ),
        ColorUtilities.ConvertHsvToRgb( _internalHue, 1.0, _internalValue ) );
      VSliderBrush = CreateHorizontalGradient( Colors.Black, ColorUtilities.ConvertHsvToRgb( _internalHue, _internalSaturation, 1.0 ) );
    }

    private void UpdateOriginalColorBrush()
    {
      OriginalColorBrush = OriginalColor.HasValue
        ? CreateFrozenBrush( ColorUtilities.ToPreviewColor( OriginalColor.Value, Kind, UseSrgbPreview ) )
        : Brushes.Transparent;
    }

    private void RebuildCheckerBrush()
    {
      CheckerBrush = ColorUtilities.CreateCheckerBrush( CheckerLightBrush, CheckerDarkBrush, 5 );
    }

    private static SolidColorBrush CreateFrozenBrush( Color color )
    {
      var brush = new SolidColorBrush( color );
      brush.Freeze();
      return brush;
    }

    private static LinearGradientBrush CreateHorizontalGradient( Color start, Color end )
    {
      var brush = new LinearGradientBrush( start, end, new Point( 0, 0.5 ), new Point( 1, 0.5 ) )
      {
        ColorInterpolationMode = ColorInterpolationMode.SRgbLinearInterpolation
      };
      brush.Freeze();
      return brush;
    }

    private void UpdateColorCodeText()
    {
      _displayedColorCode = SelectedColor.HasValue ? ColorUtilities.FormatColorCode( SelectedColor.Value, Kind, UsingAlphaChannel ) : string.Empty;
      if( _hexadecimalTextBox != null )
        _hexadecimalTextBox.Text = _displayedColorCode;
    }

    /// <summary>
    /// Sets the color to what the color code box reads, if it was edited. Text that isn't a color is put back to the color's code.
    /// </summary>
    private void CommitColorCodeText()
    {
      if( _hexadecimalTextBox == null || _hexadecimalTextBox.Text == _displayedColorCode )
        return;

      if( ColorUtilities.TryParseColor( _hexadecimalTextBox.Text, Kind, UsingAlphaChannel, out var parsed ) && !Nullable.Equals( SelectedColor, parsed ) )
        SelectedColor = parsed; // Updates the text
      else
        _hexadecimalTextBox.Text = _displayedColorCode;
    }

    #endregion //Methods
  }
}
