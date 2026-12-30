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
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using Xceed.Wpf.Toolkit.Core.Utilities;

namespace Xceed.Wpf.Toolkit
{
  public enum ColorMode
  {
    ColorPalette,
    ColorCanvas
  }

  public enum ColorSortingMode
  {
    Alphabetical,
    HueSaturationBrightness
  }

  [TemplatePart( Name = PART_AvailableColors, Type = typeof( ListBox ) )]
  [TemplatePart( Name = PART_StandardColors, Type = typeof( ListBox ) )]
  [TemplatePart( Name = PART_RecentColors, Type = typeof( ListBox ) )]
  [TemplatePart( Name = PART_InlineRecentColors, Type = typeof( ListBox ) )]
  [TemplatePart( Name = PART_PinnedColors, Type = typeof( ListBox ) )]
  [TemplatePart( Name = PART_PinColorButton, Type = typeof( ButtonBase ) )]
  [TemplatePart( Name = PART_ColorCanvas, Type = typeof( ColorCanvas ) )]
  [TemplatePart( Name = PART_ColorPickerToggleButton, Type = typeof( ToggleButton ) )]
  [TemplatePart( Name = PART_ColorPickerPalettePopup, Type = typeof( Popup ) )]
  public class ColorPicker : Control
  {
    private const string PART_AvailableColors = "PART_AvailableColors";
    private const string PART_StandardColors = "PART_StandardColors";
    private const string PART_RecentColors = "PART_RecentColors";
    private const string PART_InlineRecentColors = "PART_InlineRecentColors";
    private const string PART_PinnedColors = "PART_PinnedColors";
    private const string PART_PinColorButton = "PART_PinColorButton";
    private const string PART_ColorCanvas = "PART_ColorCanvas";
    private const string PART_ColorPickerToggleButton = "PART_ColorPickerToggleButton";
    private const string PART_ColorPickerPalettePopup = "PART_ColorPickerPalettePopup";

    private const int MaxRecentColorsCount = 12;
    private const int MaxPinnedColorsCount = 12;

    #region Shared Session Swatches

    // The recent (when UseSharedRecentColors) and pinned colors the pickers of each kind share, indexed by kind: an HdrFloat
    // picker's colors would be clamped when picked in a Byte one. Per thread, as a collection can only change on the thread
    // whose pickers show it.
    [ThreadStatic]
    private static ObservableCollection<ColorItem>[] t_sharedRecentColors;
    [ThreadStatic]
    private static ObservableCollection<ColorItem>[] t_sharedPinnedColors;

    private static ObservableCollection<ColorItem> SharedRecentColors( ColorPickerKind kind ) => SharedSwatches( ref t_sharedRecentColors, kind );
    private static ObservableCollection<ColorItem> SharedPinnedColors( ColorPickerKind kind ) => SharedSwatches( ref t_sharedPinnedColors, kind );

    private static ObservableCollection<ColorItem> SharedSwatches( ref ObservableCollection<ColorItem>[] byKind, ColorPickerKind kind )
    {
      byKind ??= new[] { new ObservableCollection<ColorItem>(), new ObservableCollection<ColorItem>() };
      return byKind[ ( int )kind ];
    }

    #endregion //Shared Session Swatches

    #region Members

    private ListBox _availableColors;
    private ListBox _standardColors;
    private ListBox _recentColors;
    private ListBox _inlineRecentColors;
    private ListBox _pinnedColors;
    private ButtonBase _pinColorButton;
    private ColorCanvas _colorCanvas;
    private ToggleButton _toggleButton;
    private Popup _popup;
    private Color? _initialColor;
    private bool _selectionChanged;
    private bool _isEyedropperActive;

    #endregion //Members

    #region Properties

    #region AdvancedTabHeader

    public static readonly DependencyProperty AdvancedTabHeaderProperty = DependencyProperty.Register(
      "AdvancedTabHeader", typeof( string ), typeof( ColorPicker ), new UIPropertyMetadata( "Picker" ) );
    public string AdvancedTabHeader
    {
      get => ( string )GetValue( AdvancedTabHeaderProperty );
      set => SetValue( AdvancedTabHeaderProperty, value );
    }

    #endregion //AdvancedTabHeader

    #region AvailableColors

    public static readonly DependencyProperty AvailableColorsProperty = DependencyProperty.Register(
      "AvailableColors", typeof( ObservableCollection<ColorItem> ), typeof( ColorPicker ), new UIPropertyMetadata( CreateAvailableColors() ) );
    public ObservableCollection<ColorItem> AvailableColors
    {
      get => ( ObservableCollection<ColorItem> )GetValue( AvailableColorsProperty );
      set => SetValue( AvailableColorsProperty, value );
    }

    #endregion //AvailableColors

    #region AvailableColorsSortingMode

    public static readonly DependencyProperty AvailableColorsSortingModeProperty = DependencyProperty.Register(
      "AvailableColorsSortingMode", typeof( ColorSortingMode ), typeof( ColorPicker ), new UIPropertyMetadata( ColorSortingMode.Alphabetical, OnAvailableColorsSortingModeChanged ) );
    public ColorSortingMode AvailableColorsSortingMode
    {
      get => ( ColorSortingMode )GetValue( AvailableColorsSortingModeProperty );
      set => SetValue( AvailableColorsSortingModeProperty, value );
    }

    private static void OnAvailableColorsSortingModeChanged( DependencyObject d, DependencyPropertyChangedEventArgs e )
    {
      if( d is ColorPicker colorPicker )
        colorPicker.OnAvailableColorsSortingModeChanged( ( ColorSortingMode )e.OldValue, ( ColorSortingMode )e.NewValue );
    }

    private void OnAvailableColorsSortingModeChanged( ColorSortingMode oldValue, ColorSortingMode newValue )
    {
      var lcv = ( ListCollectionView )CollectionViewSource.GetDefaultView( AvailableColors );
      if( lcv != null )
      {
        lcv.CustomSort = ( AvailableColorsSortingMode == ColorSortingMode.HueSaturationBrightness )
                          ? new ColorSorter()
                          : null;
      }
    }

    #endregion //AvailableColorsSortingMode

    #region AvailableColorsHeader

    public static readonly DependencyProperty AvailableColorsHeaderProperty = DependencyProperty.Register(
      "AvailableColorsHeader", typeof( string ), typeof( ColorPicker ), new UIPropertyMetadata( "Named Colors" ) );
    public string AvailableColorsHeader
    {
      get => ( string )GetValue( AvailableColorsHeaderProperty );
      set => SetValue( AvailableColorsHeaderProperty, value );
    }

    #endregion //AvailableColorsHeader

    #region ButtonStyle

    public static readonly DependencyProperty ButtonStyleProperty = DependencyProperty.Register(
      "ButtonStyle", typeof( Style ), typeof( ColorPicker ) );
    public Style ButtonStyle
    {
      get => ( Style )GetValue( ButtonStyleProperty );
      set => SetValue( ButtonStyleProperty, value );
    }

    #endregion //ButtonStyle

    #region DisplayColorAndName

    public static readonly DependencyProperty DisplayColorAndNameProperty = DependencyProperty.Register(
      "DisplayColorAndName", typeof( bool ), typeof( ColorPicker ), new UIPropertyMetadata( false ) );
    public bool DisplayColorAndName
    {
      get => ( bool )GetValue( DisplayColorAndNameProperty );
      set => SetValue( DisplayColorAndNameProperty, value );
    }

    #endregion //DisplayColorAndName

    #region DisplayColorTooltip

    public static readonly DependencyProperty DisplayColorTooltipProperty = DependencyProperty.Register(
      "DisplayColorTooltip", typeof( bool ), typeof( ColorPicker ), new UIPropertyMetadata( true ) );
    public bool DisplayColorTooltip
    {
      get => ( bool )GetValue( DisplayColorTooltipProperty );
      set => SetValue( DisplayColorTooltipProperty, value );
    }

    #endregion //DisplayColorTooltip

    #region ColorMode

    public static readonly DependencyProperty ColorModeProperty = DependencyProperty.Register(
      "ColorMode", typeof( ColorMode ), typeof( ColorPicker ), new UIPropertyMetadata( ColorMode.ColorCanvas ) );
    public ColorMode ColorMode
    {
      get => ( ColorMode )GetValue( ColorModeProperty );
      set => SetValue( ColorModeProperty, value );
    }

    #endregion //ColorMode

    #region Kind / Canvas Option Properties

    /// <summary>What the picker edits. Set by each usage for the value it's bound to.</summary>
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
      "Kind", typeof( ColorPickerKind ), typeof( ColorPicker ), new UIPropertyMetadata( ColorPickerKind.Byte, OnKindChanged ) );
    public ColorPickerKind Kind
    {
      get => ( ColorPickerKind )GetValue( KindProperty );
      set => SetValue( KindProperty, value );
    }

    /// <summary>
    /// HdrFloat only: show and edit the linear color in sRGB (on), or show and edit its raw linear values as they are (off).
    /// </summary>
    public static readonly DependencyProperty UseSrgbPreviewProperty = DependencyProperty.Register(
      "UseSrgbPreview", typeof( bool ), typeof( ColorPicker ), new UIPropertyMetadata( true, OnColorInterpretationChanged ) );
    public bool UseSrgbPreview
    {
      get => ( bool )GetValue( UseSrgbPreviewProperty );
      set => SetValue( UseSrgbPreviewProperty, value );
    }

    // The shared swatches the picker shows are its kind's
    private static void OnKindChanged( DependencyObject d, DependencyPropertyChangedEventArgs e )
    {
      if( d is ColorPicker picker )
      {
        var oldKind = ( ColorPickerKind )e.OldValue;
        var newKind = ( ColorPickerKind )e.NewValue;
        if( ReferenceEquals( picker.RecentColors, SharedRecentColors( oldKind ) ) )
          picker.SetCurrentValue( RecentColorsProperty, SharedRecentColors( newKind ) );
        if( ReferenceEquals( picker.PinnedColors, SharedPinnedColors( oldKind ) ) )
          picker.SetCurrentValue( PinnedColorsProperty, SharedPinnedColors( newKind ) );
      }
      OnColorInterpretationChanged( d, e );
    }

    private static void OnColorInterpretationChanged( DependencyObject d, DependencyPropertyChangedEventArgs e )
    {
      if( d is ColorPicker picker )
      {
        picker.SelectedColorText = picker.GetFormatedColorString( picker.SelectedColor );
        picker.UpdatePreviewBrushes();
      }
    }

    public static readonly DependencyProperty ShowEyedropperProperty = DependencyProperty.Register(
      "ShowEyedropper", typeof( bool ), typeof( ColorPicker ), new UIPropertyMetadata( true ) );
    public bool ShowEyedropper
    {
      get => ( bool )GetValue( ShowEyedropperProperty );
      set => SetValue( ShowEyedropperProperty, value );
    }

    public static readonly DependencyProperty ShowPinnedColorsProperty = DependencyProperty.Register(
      "ShowPinnedColors", typeof( bool ), typeof( ColorPicker ), new UIPropertyMetadata( true ) );
    public bool ShowPinnedColors
    {
      get => ( bool )GetValue( ShowPinnedColorsProperty );
      set => SetValue( ShowPinnedColorsProperty, value );
    }

    public static readonly DependencyProperty UseSharedRecentColorsProperty = DependencyProperty.Register(
      "UseSharedRecentColors", typeof( bool ), typeof( ColorPicker ), new UIPropertyMetadata( true, OnUseSharedRecentColorsChanged ) );
    public bool UseSharedRecentColors
    {
      get => ( bool )GetValue( UseSharedRecentColorsProperty );
      set => SetValue( UseSharedRecentColorsProperty, value );
    }

    private static void OnUseSharedRecentColorsChanged( DependencyObject d, DependencyPropertyChangedEventArgs e )
    {
      if( d is ColorPicker picker )
      {
        picker.SetCurrentValue( RecentColorsProperty, ( bool )e.NewValue ? SharedRecentColors( picker.Kind ) : new ObservableCollection<ColorItem>() );
      }
    }

    public static readonly DependencyProperty PinnedColorsProperty = DependencyProperty.Register(
      "PinnedColors", typeof( ObservableCollection<ColorItem> ), typeof( ColorPicker ), new UIPropertyMetadata( null ) );
    public ObservableCollection<ColorItem> PinnedColors
    {
      get => ( ObservableCollection<ColorItem> )GetValue( PinnedColorsProperty );
      set => SetValue( PinnedColorsProperty, value );
    }

    #endregion //Kind / Canvas Option Properties

    #region Themeable Chrome Brushes

    public static readonly DependencyProperty DropDownBackgroundProperty = DependencyProperty.Register(
      "DropDownBackground", typeof( Brush ), typeof( ColorPicker ), new UIPropertyMetadata( null ) );
    public Brush DropDownBackground
    {
      get => ( Brush )GetValue( DropDownBackgroundProperty );
      set => SetValue( DropDownBackgroundProperty, value );
    }

    public static readonly DependencyProperty HeaderBackgroundProperty = DependencyProperty.Register(
      "HeaderBackground", typeof( Brush ), typeof( ColorPicker ), new UIPropertyMetadata( null ) );
    public Brush HeaderBackground
    {
      get => ( Brush )GetValue( HeaderBackgroundProperty );
      set => SetValue( HeaderBackgroundProperty, value );
    }

    public static readonly DependencyProperty HeaderForegroundProperty = DependencyProperty.Register(
      "HeaderForeground", typeof( Brush ), typeof( ColorPicker ), new UIPropertyMetadata( Brushes.Black ) );
    public Brush HeaderForeground
    {
      get => ( Brush )GetValue( HeaderForegroundProperty );
      set => SetValue( HeaderForegroundProperty, value );
    }

    public static readonly DependencyProperty TabBackgroundProperty = DependencyProperty.Register(
      "TabBackground", typeof( Brush ), typeof( ColorPicker ), new UIPropertyMetadata( null ) );
    public Brush TabBackground
    {
      get => ( Brush )GetValue( TabBackgroundProperty );
      set => SetValue( TabBackgroundProperty, value );
    }

    public static readonly DependencyProperty TabForegroundProperty = DependencyProperty.Register(
      "TabForeground", typeof( Brush ), typeof( ColorPicker ), new UIPropertyMetadata( Brushes.Black ) );
    public Brush TabForeground
    {
      get => ( Brush )GetValue( TabForegroundProperty );
      set => SetValue( TabForegroundProperty, value );
    }

    // The canvas's brushes; they're inherited, so the ones set on a picker reach the canvas in its drop-down

    public static readonly DependencyProperty ControlBackgroundProperty = ColorCanvas.ControlBackgroundProperty.AddOwner( typeof( ColorPicker ) );
    public Brush ControlBackground
    {
      get => ( Brush )GetValue( ControlBackgroundProperty );
      set => SetValue( ControlBackgroundProperty, value );
    }

    public static readonly DependencyProperty ControlHoverBackgroundProperty = ColorCanvas.ControlHoverBackgroundProperty.AddOwner( typeof( ColorPicker ) );
    public Brush ControlHoverBackground
    {
      get => ( Brush )GetValue( ControlHoverBackgroundProperty );
      set => SetValue( ControlHoverBackgroundProperty, value );
    }

    public static readonly DependencyProperty ControlPressedBackgroundProperty = ColorCanvas.ControlPressedBackgroundProperty.AddOwner( typeof( ColorPicker ) );
    public Brush ControlPressedBackground
    {
      get => ( Brush )GetValue( ControlPressedBackgroundProperty );
      set => SetValue( ControlPressedBackgroundProperty, value );
    }

    public static readonly DependencyProperty ControlBorderBrushProperty = ColorCanvas.ControlBorderBrushProperty.AddOwner( typeof( ColorPicker ) );
    public Brush ControlBorderBrush
    {
      get => ( Brush )GetValue( ControlBorderBrushProperty );
      set => SetValue( ControlBorderBrushProperty, value );
    }

    public static readonly DependencyProperty AccentBrushProperty = ColorCanvas.AccentBrushProperty.AddOwner( typeof( ColorPicker ) );
    public Brush AccentBrush
    {
      get => ( Brush )GetValue( AccentBrushProperty );
      set => SetValue( AccentBrushProperty, value );
    }

    public static readonly DependencyProperty SecondaryForegroundProperty = ColorCanvas.SecondaryForegroundProperty.AddOwner( typeof( ColorPicker ) );
    public Brush SecondaryForeground
    {
      get => ( Brush )GetValue( SecondaryForegroundProperty );
      set => SetValue( SecondaryForegroundProperty, value );
    }

    public static readonly DependencyProperty CheckerLightBrushProperty = ColorCanvas.CheckerLightBrushProperty.AddOwner( typeof( ColorPicker ),
      new FrameworkPropertyMetadata( OnCheckerColorsChanged ) );
    public Brush CheckerLightBrush
    {
      get => ( Brush )GetValue( CheckerLightBrushProperty );
      set => SetValue( CheckerLightBrushProperty, value );
    }

    public static readonly DependencyProperty CheckerDarkBrushProperty = ColorCanvas.CheckerDarkBrushProperty.AddOwner( typeof( ColorPicker ),
      new FrameworkPropertyMetadata( OnCheckerColorsChanged ) );
    public Brush CheckerDarkBrush
    {
      get => ( Brush )GetValue( CheckerDarkBrushProperty );
      set => SetValue( CheckerDarkBrushProperty, value );
    }

    private static void OnCheckerColorsChanged( DependencyObject d, DependencyPropertyChangedEventArgs e )
    {
      if( d is ColorPicker picker )
        picker.RebuildCheckerBrush();
    }

    #endregion //Themeable Chrome Brushes

    #region Read-Only Preview Properties

    private static readonly DependencyPropertyKey InitialColorPropertyKey = DependencyProperty.RegisterReadOnly(
      "InitialColor", typeof( Color? ), typeof( ColorPicker ), new PropertyMetadata( null ) );
    public static readonly DependencyProperty InitialColorProperty = InitialColorPropertyKey.DependencyProperty;
    public Color? InitialColor
    {
      get => ( Color? )GetValue( InitialColorProperty );
      private set => SetValue( InitialColorPropertyKey, value );
    }

    private static readonly DependencyPropertyKey IsCurrentColorHdrPropertyKey = DependencyProperty.RegisterReadOnly(
      "IsCurrentColorHdr", typeof( bool ), typeof( ColorPicker ), new PropertyMetadata( false ) );
    public static readonly DependencyProperty IsCurrentColorHdrProperty = IsCurrentColorHdrPropertyKey.DependencyProperty;
    /// <summary>Whether an HdrFloat color has a channel outside [0, 1].</summary>
    public bool IsCurrentColorHdr
    {
      get => ( bool )GetValue( IsCurrentColorHdrProperty );
      private set => SetValue( IsCurrentColorHdrPropertyKey, value );
    }

    private static readonly DependencyPropertyKey PreviewColorBrushPropertyKey = DependencyProperty.RegisterReadOnly(
      "PreviewColorBrush", typeof( Brush ), typeof( ColorPicker ), new PropertyMetadata( Brushes.Transparent ) );
    public static readonly DependencyProperty PreviewColorBrushProperty = PreviewColorBrushPropertyKey.DependencyProperty;
    /// <summary>The selected color as its swatch shows it (see <see cref="ColorUtilities.ToPreviewColor"/>).</summary>
    public Brush PreviewColorBrush
    {
      get => ( Brush )GetValue( PreviewColorBrushProperty );
      private set => SetValue( PreviewColorBrushPropertyKey, value );
    }

    private static readonly DependencyPropertyKey OpaquePreviewColorBrushPropertyKey = DependencyProperty.RegisterReadOnly(
      "OpaquePreviewColorBrush", typeof( Brush ), typeof( ColorPicker ), new PropertyMetadata( Brushes.Transparent ) );
    public static readonly DependencyProperty OpaquePreviewColorBrushProperty = OpaquePreviewColorBrushPropertyKey.DependencyProperty;
    /// <summary>
    /// <see cref="PreviewColorBrush"/> with its alpha forced to opaque, so the swatch can still show the color's hue
    /// when its alpha is low or zero.
    /// </summary>
    public Brush OpaquePreviewColorBrush
    {
      get => ( Brush )GetValue( OpaquePreviewColorBrushProperty );
      private set => SetValue( OpaquePreviewColorBrushPropertyKey, value );
    }

    private static readonly DependencyPropertyKey CheckerBrushPropertyKey = DependencyProperty.RegisterReadOnly(
      "CheckerBrush", typeof( Brush ), typeof( ColorPicker ), new PropertyMetadata( null ) );
    public static readonly DependencyProperty CheckerBrushProperty = CheckerBrushPropertyKey.DependencyProperty;
    public Brush CheckerBrush
    {
      get => ( Brush )GetValue( CheckerBrushProperty );
      private set => SetValue( CheckerBrushPropertyKey, value );
    }

    #endregion //Read-Only Preview Properties

    #region IsOpen

    public static readonly DependencyProperty IsOpenProperty = DependencyProperty.Register(
      "IsOpen", typeof( bool ), typeof( ColorPicker ), new UIPropertyMetadata( false, OnIsOpenChanged ) );
    public bool IsOpen
    {
      get => ( bool )GetValue( IsOpenProperty );
      set => SetValue( IsOpenProperty, value );
    }

    private static void OnIsOpenChanged( DependencyObject d, DependencyPropertyChangedEventArgs e )
    {
      if( d is ColorPicker colorPicker )
        colorPicker.OnIsOpenChanged( ( bool )e.OldValue, ( bool )e.NewValue );
    }

    private void OnIsOpenChanged( bool oldValue, bool newValue )
    {
      // The eyedropper closes the drop-down while picking and reopens it after, all within the one edit
      if( _isEyedropperActive )
        return;

      if( newValue )
      {
        _initialColor = SelectedColor;
        InitialColor = SelectedColor;
      }
      else if( SelectedColor.HasValue && !Nullable.Equals( SelectedColor, _initialColor ) )
      {
        RecordRecentColor( SelectedColor.Value );
      }

      var args = new RoutedEventArgs( newValue ? OpenedEvent : ClosedEvent, this );
      RaiseEvent( args );
    }

    #endregion //IsOpen

    #region MaxDropDownWidth

    public static readonly DependencyProperty MaxDropDownWidthProperty = DependencyProperty.Register(
      "MaxDropDownWidth", typeof( double ), typeof( ColorPicker ), new UIPropertyMetadata( 320d ) );
    public double MaxDropDownWidth
    {
      get => ( double )GetValue( MaxDropDownWidthProperty );
      set => SetValue( MaxDropDownWidthProperty, value );
    }

    #endregion //MaxDropDownWidth

    #region RecentColors

    public static readonly DependencyProperty RecentColorsProperty = DependencyProperty.Register(
      "RecentColors", typeof( ObservableCollection<ColorItem> ), typeof( ColorPicker ), new UIPropertyMetadata( null ) );
    public ObservableCollection<ColorItem> RecentColors
    {
      get => ( ObservableCollection<ColorItem> )GetValue( RecentColorsProperty );
      set => SetValue( RecentColorsProperty, value );
    }

    #endregion //RecentColors

    #region RecentColorsHeader

    public static readonly DependencyProperty RecentColorsHeaderProperty = DependencyProperty.Register(
      "RecentColorsHeader", typeof( string ), typeof( ColorPicker ), new UIPropertyMetadata( "Recent" ) );
    public string RecentColorsHeader
    {
      get => ( string )GetValue( RecentColorsHeaderProperty );
      set => SetValue( RecentColorsHeaderProperty, value );
    }

    #endregion //RecentColorsHeader

    #region SelectedColor

    public static readonly DependencyProperty SelectedColorProperty = DependencyProperty.Register(
      "SelectedColor", typeof( Color? ), typeof( ColorPicker ),
      new FrameworkPropertyMetadata( null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnSelectedColorPropertyChanged ) );
    public Color? SelectedColor
    {
      get => ( Color? )GetValue( SelectedColorProperty );
      set => SetValue( SelectedColorProperty, value );
    }

    private static void OnSelectedColorPropertyChanged( DependencyObject d, DependencyPropertyChangedEventArgs e )
    {
      if( d is ColorPicker colorPicker )
        colorPicker.OnSelectedColorChanged( ( Color? )e.OldValue, ( Color? )e.NewValue );
    }

    private void OnSelectedColorChanged( Color? oldValue, Color? newValue )
    {
      SelectedColorText = GetFormatedColorString( newValue );
      UpdatePreviewBrushes();

      var args = new RoutedPropertyChangedEventArgs<Color?>( oldValue, newValue )
      {
        RoutedEvent = SelectedColorChangedEvent
      };
      RaiseEvent( args );
    }

    #endregion //SelectedColor

    #region SelectedColorText

    public static readonly DependencyProperty SelectedColorTextProperty = DependencyProperty.Register(
      "SelectedColorText", typeof( string ), typeof( ColorPicker ), new UIPropertyMetadata( "" ) );
    public string SelectedColorText
    {
      get => ( string )GetValue( SelectedColorTextProperty );
      protected set => SetValue( SelectedColorTextProperty, value );
    }

    #endregion //SelectedColorText

    #region Visibility Flags

    public static readonly DependencyProperty ShowTabHeadersProperty = DependencyProperty.Register(
      "ShowTabHeaders", typeof( bool ), typeof( ColorPicker ), new UIPropertyMetadata( true ) );
    public bool ShowTabHeaders
    {
      get => ( bool )GetValue( ShowTabHeadersProperty );
      set => SetValue( ShowTabHeadersProperty, value );
    }

    public static readonly DependencyProperty ShowAvailableColorsProperty = DependencyProperty.Register(
      "ShowAvailableColors", typeof( bool ), typeof( ColorPicker ), new UIPropertyMetadata( true ) );
    public bool ShowAvailableColors
    {
      get => ( bool )GetValue( ShowAvailableColorsProperty );
      set => SetValue( ShowAvailableColorsProperty, value );
    }

    public static readonly DependencyProperty ShowRecentColorsProperty = DependencyProperty.Register(
      "ShowRecentColors", typeof( bool ), typeof( ColorPicker ), new UIPropertyMetadata( true ) );
    public bool ShowRecentColors
    {
      get => ( bool )GetValue( ShowRecentColorsProperty );
      set => SetValue( ShowRecentColorsProperty, value );
    }

    public static readonly DependencyProperty ShowStandardColorsProperty = DependencyProperty.Register(
      "ShowStandardColors", typeof( bool ), typeof( ColorPicker ), new UIPropertyMetadata( true ) );
    public bool ShowStandardColors
    {
      get => ( bool )GetValue( ShowStandardColorsProperty );
      set => SetValue( ShowStandardColorsProperty, value );
    }

    public static readonly DependencyProperty ShowDropDownButtonProperty = DependencyProperty.Register(
      "ShowDropDownButton", typeof( bool ), typeof( ColorPicker ), new UIPropertyMetadata( true ) );
    public bool ShowDropDownButton
    {
      get => ( bool )GetValue( ShowDropDownButtonProperty );
      set => SetValue( ShowDropDownButtonProperty, value );
    }

    #endregion //Visibility Flags

    #region StandardTabHeader & StandardColors

    public static readonly DependencyProperty StandardTabHeaderProperty = DependencyProperty.Register(
      "StandardTabHeader", typeof( string ), typeof( ColorPicker ), new UIPropertyMetadata( "Palette" ) );
    public string StandardTabHeader
    {
      get => ( string )GetValue( StandardTabHeaderProperty );
      set => SetValue( StandardTabHeaderProperty, value );
    }

    public static readonly DependencyProperty StandardColorsProperty = DependencyProperty.Register(
      "StandardColors", typeof( ObservableCollection<ColorItem> ), typeof( ColorPicker ), new UIPropertyMetadata( CreateStandardColors() ) );
    public ObservableCollection<ColorItem> StandardColors
    {
      get => ( ObservableCollection<ColorItem> )GetValue( StandardColorsProperty );
      set => SetValue( StandardColorsProperty, value );
    }

    public static readonly DependencyProperty StandardColorsHeaderProperty = DependencyProperty.Register(
      "StandardColorsHeader", typeof( string ), typeof( ColorPicker ), new UIPropertyMetadata( "Standard Colors" ) );
    public string StandardColorsHeader
    {
      get => ( string )GetValue( StandardColorsHeaderProperty );
      set => SetValue( StandardColorsHeaderProperty, value );
    }

    #endregion //StandardTabHeader & StandardColors

    #region UsingAlphaChannel

    public static readonly DependencyProperty UsingAlphaChannelProperty = DependencyProperty.Register(
      "UsingAlphaChannel", typeof( bool ), typeof( ColorPicker ),
      new FrameworkPropertyMetadata( true, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnUsingAlphaChannelPropertyChanged ) );
    public bool UsingAlphaChannel
    {
      get => ( bool )GetValue( UsingAlphaChannelProperty );
      set => SetValue( UsingAlphaChannelProperty, value );
    }

    private static void OnUsingAlphaChannelPropertyChanged( DependencyObject d, DependencyPropertyChangedEventArgs e )
    {
      if( d is ColorPicker colorPicker )
        colorPicker.OnUsingAlphaChannelChanged();
    }

    private void OnUsingAlphaChannelChanged()
    {
      SelectedColorText = GetFormatedColorString( SelectedColor );
    }

    #endregion //UsingAlphaChannel

    #endregion //Properties

    #region Constructors

    static ColorPicker()
    {
      DefaultStyleKeyProperty.OverrideMetadata( typeof( ColorPicker ), new FrameworkPropertyMetadata( typeof( ColorPicker ) ) );
    }

    public ColorPicker()
    {
      SetCurrentValue( RecentColorsProperty, UseSharedRecentColors ? SharedRecentColors( Kind ) : new ObservableCollection<ColorItem>() );
      SetCurrentValue( PinnedColorsProperty, SharedPinnedColors( Kind ) );
      RebuildCheckerBrush();

      Keyboard.AddKeyDownHandler( this, OnKeyDown );
      Mouse.AddPreviewMouseDownOutsideCapturedElementHandler( this, OnMouseDownOutsideCapturedElement );
    }

    #endregion //Constructors

    #region Base Class Overrides

    public override void OnApplyTemplate()
    {
      base.OnApplyTemplate();

      UnhookTemplateParts();

      _availableColors = GetTemplateChild( PART_AvailableColors ) as ListBox;
      if( _availableColors != null )
        _availableColors.SelectionChanged += Color_SelectionChanged;

      _standardColors = GetTemplateChild( PART_StandardColors ) as ListBox;
      if( _standardColors != null )
        _standardColors.SelectionChanged += Color_SelectionChanged;

      _recentColors = GetTemplateChild( PART_RecentColors ) as ListBox;
      if( _recentColors != null )
        _recentColors.SelectionChanged += Color_SelectionChanged;

      _inlineRecentColors = GetTemplateChild( PART_InlineRecentColors ) as ListBox;
      if( _inlineRecentColors != null )
        _inlineRecentColors.SelectionChanged += InlineSwatch_SelectionChanged;

      _pinnedColors = GetTemplateChild( PART_PinnedColors ) as ListBox;
      if( _pinnedColors != null )
      {
        _pinnedColors.SelectionChanged += InlineSwatch_SelectionChanged;
        _pinnedColors.PreviewMouseRightButtonUp += PinnedColors_PreviewMouseRightButtonUp;
      }

      _pinColorButton = GetTemplateChild( PART_PinColorButton ) as ButtonBase;
      if( _pinColorButton != null )
        _pinColorButton.Click += PinColorButton_Click;

      _colorCanvas = GetTemplateChild( PART_ColorCanvas ) as ColorCanvas;
      if( _colorCanvas != null )
        _colorCanvas.EyedropperRequested += ColorCanvas_EyedropperRequested;

      _popup = GetTemplateChild( PART_ColorPickerPalettePopup ) as Popup;
      if( _popup != null )
        _popup.Opened += Popup_Opened;

      _toggleButton = Template.FindName( PART_ColorPickerToggleButton, this ) as ToggleButton;

      UpdatePreviewBrushes();
    }

    private void UnhookTemplateParts()
    {
      if( _availableColors != null ) _availableColors.SelectionChanged -= Color_SelectionChanged;
      if( _standardColors != null ) _standardColors.SelectionChanged -= Color_SelectionChanged;
      if( _recentColors != null ) _recentColors.SelectionChanged -= Color_SelectionChanged;
      if( _inlineRecentColors != null ) _inlineRecentColors.SelectionChanged -= InlineSwatch_SelectionChanged;
      if( _pinnedColors != null )
      {
        _pinnedColors.SelectionChanged -= InlineSwatch_SelectionChanged;
        _pinnedColors.PreviewMouseRightButtonUp -= PinnedColors_PreviewMouseRightButtonUp;
      }
      if( _pinColorButton != null ) _pinColorButton.Click -= PinColorButton_Click;
      if( _colorCanvas != null )
        _colorCanvas.EyedropperRequested -= ColorCanvas_EyedropperRequested;
      if( _popup != null ) _popup.Opened -= Popup_Opened;
    }

    protected override void OnMouseUp( MouseButtonEventArgs e )
    {
      base.OnMouseUp( e );

      if( _selectionChanged )
      {
        CloseColorPicker( true );
        _selectionChanged = false;
      }
    }

    #endregion //Base Class Overrides

    #region Event Handlers

    private void OnKeyDown( object sender, KeyEventArgs e )
    {
      if( !IsOpen )
      {
        if( KeyboardUtilities.IsKeyModifyingPopupState( e ) )
        {
          IsOpen = true;
          e.Handled = true;
        }
      }
      else
      {
        if( KeyboardUtilities.IsKeyModifyingPopupState( e ) )
        {
          CloseColorPicker( true );
          e.Handled = true;
        }
        else if( e.Key == Key.Escape )
        {
          SelectedColor = _initialColor;
          CloseColorPicker( true );
          e.Handled = true;
        }
      }
    }

    private void OnMouseDownOutsideCapturedElement( object sender, MouseButtonEventArgs e )
    {
      if( !_isEyedropperActive )
      {
        CloseColorPicker( true );
      }
    }

    private void Color_SelectionChanged( object sender, SelectionChangedEventArgs e )
    {
      if( sender is not ListBox lb || e.AddedItems.Count == 0 )
        return;

      var colorItem = ( ColorItem )e.AddedItems[ 0 ];
      if( colorItem.Color.HasValue )
      {
        SelectedColor = ColorUtilities.ToKind( colorItem.Color.Value, Kind, UsingAlphaChannel );
        // A Byte picker shows a named color's name, if it's still that color without alpha; an HdrFloat one always its code
        if( Kind == ColorPickerKind.Byte && !string.IsNullOrEmpty( colorItem.Name ) && SelectedColor == colorItem.Color )
          SelectedColorText = colorItem.Name;
        RecordRecentColor( SelectedColor.Value );
      }
      _selectionChanged = true;
      lb.SelectedIndex = -1;
    }

    private void InlineSwatch_SelectionChanged( object sender, SelectionChangedEventArgs e )
    {
      if( sender is not ListBox lb || e.AddedItems.Count == 0 )
        return;

      var colorItem = ( ColorItem )e.AddedItems[ 0 ];
      if( colorItem.Color.HasValue )
        SelectedColor = ColorUtilities.ToKind( colorItem.Color.Value, Kind, UsingAlphaChannel );
      lb.SelectedIndex = -1;
    }

    private void PinColorButton_Click( object sender, RoutedEventArgs e )
    {
      if( !SelectedColor.HasValue || PinnedColors == null )
        return;

      var item = new ColorItem( SelectedColor.Value, GetFormatedColorString( SelectedColor.Value ) );
      for( int i = 0; i < PinnedColors.Count; i++ )
      {
        if( Nullable.Equals( PinnedColors[ i ].Color, item.Color ) )
          return;
      }

      PinnedColors.Insert( 0, item );
      while( PinnedColors.Count > MaxPinnedColorsCount )
        PinnedColors.RemoveAt( PinnedColors.Count - 1 );
    }

    private void PinnedColors_PreviewMouseRightButtonUp( object sender, MouseButtonEventArgs e )
    {
      if( PinnedColors == null )
        return;

      var dep = e.OriginalSource as DependencyObject;
      while( dep != null && dep is not ListBoxItem )
        dep = VisualTreeHelper.GetParent( dep );

      if( dep is ListBoxItem item && item.DataContext is ColorItem colorItem )
      {
        PinnedColors.Remove( colorItem );
        e.Handled = true;
      }
    }

    /// <summary>
    /// Picks from the screen with the drop-down closed so it doesn't hide what's under it, then reopens it. Closing and
    /// reopening it doesn't end the edit: the original color, and what Escape reverts to, stay what they were when it opened.
    /// </summary>
    private void ColorCanvas_EyedropperRequested( object sender, RoutedEventArgs e )
    {
      e.Handled = true;
      if( _isEyedropperActive )
        return;

      Color? beforePick = SelectedColor;
      _isEyedropperActive = true;
      IsOpen = false;

      // Picking ends even when setting the color throws (a SelectedColorChanged handler can): otherwise the picker would
      // stay picking, and never open, close or pick again
      ScreenColorPicker.StartPicking(
        _colorCanvas.ApplyPickedScreenColor,
        picked =>
        {
          try
          {
            _colorCanvas.ApplyPickedScreenColor( picked );
          }
          finally
          {
            EndEyedropper();
          }
        },
        () =>
        {
          try
          {
            SelectedColor = beforePick;
          }
          finally
          {
            EndEyedropper();
          }
        } );
    }

    private void EndEyedropper()
    {
      IsOpen = true;
      _isEyedropperActive = false;
    }

    private void Popup_Opened( object sender, EventArgs e )
    {
      if( ColorMode == ColorMode.ColorPalette )
      {
        if( _availableColors != null && ShowAvailableColors )
          FocusOnListBoxItem( _availableColors );
        else if( _standardColors != null && ShowStandardColors )
          FocusOnListBoxItem( _standardColors );
        else if( _recentColors != null && ShowRecentColors )
          FocusOnListBoxItem( _recentColors );
      }
    }

    private void FocusOnListBoxItem( ListBox listBox )
    {
      var listBoxItem = ( ListBoxItem )listBox.ItemContainerGenerator.ContainerFromItem( listBox.SelectedItem );
      if( listBoxItem == null && listBox.Items.Count > 0 )
        listBoxItem = ( ListBoxItem )listBox.ItemContainerGenerator.ContainerFromItem( listBox.Items[ 0 ] );
      listBoxItem?.Focus();
    }

    #endregion //Event Handlers

    #region Events

    public static readonly RoutedEvent SelectedColorChangedEvent = EventManager.RegisterRoutedEvent(
      "SelectedColorChanged", RoutingStrategy.Bubble, typeof( RoutedPropertyChangedEventHandler<Color?> ), typeof( ColorPicker ) );
    public event RoutedPropertyChangedEventHandler<Color?> SelectedColorChanged
    {
      add => AddHandler( SelectedColorChangedEvent, value );
      remove => RemoveHandler( SelectedColorChangedEvent, value );
    }

    public static readonly RoutedEvent OpenedEvent = EventManager.RegisterRoutedEvent(
      "OpenedEvent", RoutingStrategy.Bubble, typeof( RoutedEventHandler ), typeof( ColorPicker ) );
    public event RoutedEventHandler Opened
    {
      add => AddHandler( OpenedEvent, value );
      remove => RemoveHandler( OpenedEvent, value );
    }

    public static readonly RoutedEvent ClosedEvent = EventManager.RegisterRoutedEvent(
      "ClosedEvent", RoutingStrategy.Bubble, typeof( RoutedEventHandler ), typeof( ColorPicker ) );
    public event RoutedEventHandler Closed
    {
      add => AddHandler( ClosedEvent, value );
      remove => RemoveHandler( ClosedEvent, value );
    }

    #endregion //Events

    #region Methods

    private void CloseColorPicker( bool isFocusOnColorPicker )
    {
      if( IsOpen )
        IsOpen = false;
      ReleaseMouseCapture();

      if( isFocusOnColorPicker && _toggleButton != null )
        _toggleButton.Focus();
    }

    private void RecordRecentColor( Color color )
    {
      UpdateRecentColors( new ColorItem( color, GetFormatedColorString( color ) ) );
    }

    private void UpdateRecentColors( ColorItem colorItem )
    {
      if( RecentColors == null || !colorItem.Color.HasValue )
        return;

      for( int i = RecentColors.Count - 1; i >= 0; i-- )
      {
        if( Nullable.Equals( RecentColors[ i ].Color, colorItem.Color ) )
        {
          if( i == 0 )
            return;
          RecentColors.RemoveAt( i );
        }
      }

      RecentColors.Insert( 0, colorItem );
      while( RecentColors.Count > MaxRecentColorsCount )
        RecentColors.RemoveAt( RecentColors.Count - 1 );
    }

    private void UpdatePreviewBrushes()
    {
      if( !SelectedColor.HasValue )
      {
        IsCurrentColorHdr = false;
        PreviewColorBrush = Brushes.Transparent;
        OpaquePreviewColorBrush = Brushes.Transparent;
        return;
      }

      Color c = SelectedColor.Value;
      IsCurrentColorHdr = Kind == ColorPickerKind.HdrFloat && ColorUtilities.IsHdrColor( c );

      Color previewColor = ColorUtilities.ToPreviewColor( c, Kind, UseSrgbPreview );
      var previewBrush = new SolidColorBrush( previewColor );
      previewBrush.Freeze();
      PreviewColorBrush = previewBrush;

      previewColor.A = 255;
      var opaqueBrush = new SolidColorBrush( previewColor );
      opaqueBrush.Freeze();
      OpaquePreviewColorBrush = opaqueBrush;
    }

    private void RebuildCheckerBrush()
    {
      CheckerBrush = ColorUtilities.CreateCheckerBrush( CheckerLightBrush, CheckerDarkBrush, 4 );
    }

    private string GetFormatedColorString( Color? colorToFormat )
    {
      if( !colorToFormat.HasValue )
        return string.Empty;

      // A Byte picker names a named color; otherwise it's the kind's code, whatever made the color
      Color c = colorToFormat.Value;
      if( Kind == ColorPickerKind.Byte && c.GetColorName() is { } name )
        return name;

      return ColorUtilities.FormatColorCode( c, Kind, UsingAlphaChannel );
    }

    private static ObservableCollection<ColorItem> CreateStandardColors()
    {
      var standardColors = new ObservableCollection<ColorItem>
      {
        new ColorItem( Colors.Transparent, "Transparent" ),
        new ColorItem( Colors.White, "White" ),
        new ColorItem( Colors.Gray, "Gray" ),
        new ColorItem( Colors.Black, "Black" ),
        new ColorItem( Colors.Red, "Red" ),
        new ColorItem( Colors.Green, "Green" ),
        new ColorItem( Colors.Blue, "Blue" ),
        new ColorItem( Colors.Yellow, "Yellow" ),
        new ColorItem( Colors.Orange, "Orange" ),
        new ColorItem( Colors.Purple, "Purple" )
      };
      return standardColors;
    }

    private static ObservableCollection<ColorItem> CreateAvailableColors()
    {
      var availableColors = new ObservableCollection<ColorItem>();

      foreach( var item in ColorUtilities.KnownColors )
      {
        if( !string.Equals( item.Key, "Transparent" ) )
        {
          var colorItem = new ColorItem( item.Value, item.Key );
          if( !availableColors.Contains( colorItem ) )
            availableColors.Add( colorItem );
        }
      }

      return availableColors;
    }

    #endregion //Methods
  }
}
