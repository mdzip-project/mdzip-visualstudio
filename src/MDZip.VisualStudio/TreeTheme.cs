using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using Microsoft.VisualStudio.PlatformUI;

namespace MDZip.VisualStudio
{
    /// <summary>
    /// The rows of the MDZip Contents and MDZip Search trees, in Visual
    /// Studio's tree colors. Its shared dialog style for tree rows paints an
    /// unfocused selection white in the dark theme, which hides the icons.
    /// </summary>
    internal static class TreeTheme
    {
        private static Style rowStyle;

        private static Style RowStyle => rowStyle ?? (rowStyle = (Style)XamlReader.Parse(Xaml));

        public static void Apply(TreeViewItem item)
        {
            item.Style = RowStyle;
            // Selecting a long row scrolls the tree sideways and hides its start; bring only the start into view.
            item.RequestBringIntoView += (s, e) =>
            {
                if (!e.TargetRect.IsEmpty && e.TargetRect.Width == 0) return;
                e.Handled = true;
                item.BringIntoView(new Rect(0, 0, 0, 18));
            };
        }

        private static readonly string Xaml = @"
<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
       xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
       xmlns:vs='clr-namespace:Microsoft.VisualStudio.PlatformUI;assembly=" + typeof(TreeViewColors).Assembly.FullName + @"'
       TargetType='TreeViewItem'>
  <Setter Property='Foreground' Value='{DynamicResource {x:Static vs:TreeViewColors.BackgroundTextBrushKey}}'/>
  <Setter Property='FocusVisualStyle' Value='{x:Null}'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='TreeViewItem'>
        <Grid>
          <Grid.ColumnDefinitions>
            <ColumnDefinition Width='16'/>
            <ColumnDefinition Width='Auto'/>
            <ColumnDefinition Width='*'/>
          </Grid.ColumnDefinitions>
          <Grid.RowDefinitions>
            <RowDefinition Height='Auto'/>
            <RowDefinition/>
          </Grid.RowDefinitions>
          <ToggleButton x:Name='Expander' Focusable='False' ClickMode='Press'
                        IsChecked='{Binding IsExpanded, RelativeSource={RelativeSource TemplatedParent}}'>
            <ToggleButton.Template>
              <ControlTemplate TargetType='ToggleButton'>
                <Border Background='Transparent' Width='16' Height='16'>
                  <Path x:Name='Arrow' Data='M 0 0 L 4 4 L 0 8' StrokeThickness='1.2'
                        Stroke='{DynamicResource {x:Static vs:TreeViewColors.GlyphBrushKey}}'
                        HorizontalAlignment='Center' VerticalAlignment='Center' RenderTransformOrigin='0.5,0.5'/>
                </Border>
                <ControlTemplate.Triggers>
                  <Trigger Property='IsChecked' Value='True'>
                    <Setter TargetName='Arrow' Property='RenderTransform'>
                      <Setter.Value><RotateTransform Angle='90'/></Setter.Value>
                    </Setter>
                  </Trigger>
                  <Trigger Property='IsMouseOver' Value='True'>
                    <Setter TargetName='Arrow' Property='Stroke' Value='{DynamicResource {x:Static vs:TreeViewColors.GlyphMouseOverBrushKey}}'/>
                  </Trigger>
                </ControlTemplate.Triggers>
              </ControlTemplate>
            </ToggleButton.Template>
          </ToggleButton>
          <Border x:Name='Row' Grid.Column='1' Padding='3,1,5,1' Background='Transparent' SnapsToDevicePixels='True'>
            <ContentPresenter x:Name='PART_Header' ContentSource='Header'/>
          </Border>
          <ItemsPresenter x:Name='Items' Grid.Row='1' Grid.Column='1' Grid.ColumnSpan='2'/>
        </Grid>
        <ControlTemplate.Triggers>
          <Trigger Property='IsExpanded' Value='False'>
            <Setter TargetName='Items' Property='Visibility' Value='Collapsed'/>
          </Trigger>
          <Trigger Property='HasItems' Value='False'>
            <Setter TargetName='Expander' Property='Visibility' Value='Hidden'/>
          </Trigger>
          <Trigger Property='IsSelected' Value='True'>
            <Setter TargetName='Row' Property='Background' Value='{DynamicResource {x:Static vs:TreeViewColors.SelectedItemInactiveBrushKey}}'/>
            <Setter TargetName='Row' Property='TextElement.Foreground' Value='{DynamicResource {x:Static vs:TreeViewColors.SelectedItemInactiveTextBrushKey}}'/>
          </Trigger>
          <MultiTrigger>
            <MultiTrigger.Conditions>
              <Condition Property='IsSelected' Value='True'/>
              <Condition Property='IsSelectionActive' Value='True'/>
            </MultiTrigger.Conditions>
            <Setter TargetName='Row' Property='Background' Value='{DynamicResource {x:Static vs:TreeViewColors.SelectedItemActiveBrushKey}}'/>
            <Setter TargetName='Row' Property='TextElement.Foreground' Value='{DynamicResource {x:Static vs:TreeViewColors.SelectedItemActiveTextBrushKey}}'/>
          </MultiTrigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>";
    }
}
