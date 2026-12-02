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
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using Xceed.Wpf.Toolkit.Core.Utilities;

namespace Xceed.Wpf.Toolkit
{
  [TemplatePart( Name = PART_SpectrumDisplay, Type = typeof( Rectangle ) )]
  public class ColorSpectrumSlider : Slider
  {
    private const string PART_SpectrumDisplay = "PART_SpectrumDisplay";

    #region Private Members

    private Rectangle _spectrumDisplay;
    private LinearGradientBrush _pickerBrush;

    #endregion //Private Members

    #region Constructors

    static ColorSpectrumSlider()
    {
      DefaultStyleKeyProperty.OverrideMetadata( typeof( ColorSpectrumSlider ), new FrameworkPropertyMetadata( typeof( ColorSpectrumSlider ) ) );
    }

    #endregion //Constructors

    #region Dependency Properties

    public static readonly DependencyProperty SelectedColorProperty = DependencyProperty.Register(
      "SelectedColor", typeof( Color ), typeof( ColorSpectrumSlider ), new PropertyMetadata( Colors.Red ) );

    public Color SelectedColor
    {
      get => ( Color )GetValue( SelectedColorProperty );
      set => SetValue( SelectedColorProperty, value );
    }

    #endregion //Dependency Properties

    #region Base Class Overrides

    public override void OnApplyTemplate()
    {
      base.OnApplyTemplate();

      _spectrumDisplay = GetTemplateChild( PART_SpectrumDisplay ) as Rectangle;
      CreateSpectrum();
      // Not through OnValueChanged: that raises ValueChanged, which would tell the ColorCanvas the hue was changed
      UpdateSelectedColor();
    }

    protected override void OnValueChanged( double oldValue, double newValue )
    {
      base.OnValueChanged( oldValue, newValue );
      UpdateSelectedColor();
    }

    private void UpdateSelectedColor()
    {
      SelectedColor = ColorUtilities.ConvertHsvToRgb( 360.0 - Value, 1.0, 1.0 );
    }

    #endregion //Base Class Overrides

    #region Methods

    private void CreateSpectrum()
    {
      _pickerBrush = ColorUtilities.CreateHsvSpectrumBrush( Orientation == Orientation.Vertical );
      if( _spectrumDisplay != null )
      {
        _spectrumDisplay.Fill = _pickerBrush;
      }
    }

    #endregion //Methods
  }
}
