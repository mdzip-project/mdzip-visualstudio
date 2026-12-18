using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.VisualStudio.PlatformUI;
using Microsoft.VisualStudio.Shell;

namespace MDZip.VisualStudio
{
    /// <summary>A one-line question in Visual Studio's dialog style (New Document, Rename...).</summary>
    internal sealed class InputDialog : DialogWindow
    {
        private readonly TextBox input = new TextBox();
        private readonly TextBlock error = new TextBlock();
        private readonly Button ok = new Button();
        private readonly Func<string, string> validate;

        private InputDialog(string title, string prompt, string value, Func<string, string> validate)
        {
            this.validate = validate;
            Title = title;
            HasMinimizeButton = false;
            HasMaximizeButton = false;
            SizeToContent = SizeToContent.Height;
            Width = 440;
            ResizeMode = ResizeMode.NoResize;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            SetResourceReference(BackgroundProperty, EnvironmentColors.ToolWindowBackgroundBrushKey);

            var panel = new StackPanel { Margin = new Thickness(12) };
            var label = new TextBlock { Text = prompt, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6) };
            label.SetResourceReference(TextBlock.ForegroundProperty, EnvironmentColors.ToolWindowTextBrushKey);
            panel.Children.Add(label);

            input.Text = value ?? "";
            input.Padding = new Thickness(2);
            input.SetResourceReference(StyleProperty, VsResourceKeys.TextBoxStyleKey);
            input.TextChanged += (s, e) => Check();
            panel.Children.Add(input);

            error.Foreground = System.Windows.Media.Brushes.IndianRed;
            error.TextWrapping = TextWrapping.Wrap;
            error.Margin = new Thickness(0, 6, 0, 0);
            error.Visibility = Visibility.Collapsed;
            panel.Children.Add(error);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
            ok.Content = "OK";
            ok.IsDefault = true;
            ok.MinWidth = 75;
            ok.Margin = new Thickness(0, 0, 8, 0);
            ok.SetResourceReference(StyleProperty, VsResourceKeys.ButtonStyleKey);
            ok.Click += (s, e) => { if (Check()) DialogResult = true; };
            var cancel = new Button { Content = "Cancel", IsCancel = true, MinWidth = 75 };
            cancel.SetResourceReference(StyleProperty, VsResourceKeys.ButtonStyleKey);
            buttons.Children.Add(ok);
            buttons.Children.Add(cancel);
            panel.Children.Add(buttons);

            Content = panel;
            Loaded += (s, e) =>
            {
                input.Focus();
                // Select the name without its extension, as Explorer's rename does.
                string text = input.Text;
                int start = text.LastIndexOf('/') + 1;
                int dot = text.LastIndexOf('.');
                input.Select(start, (dot > start ? dot : text.Length) - start);
                Check();
            };
        }

        private bool Check()
        {
            string problem = validate?.Invoke(input.Text);
            error.Text = problem ?? "";
            error.Visibility = string.IsNullOrEmpty(problem) ? Visibility.Collapsed : Visibility.Visible;
            ok.IsEnabled = string.IsNullOrEmpty(problem);
            return string.IsNullOrEmpty(problem);
        }

        /// <summary>The text entered, or null when cancelled.</summary>
        public static string Ask(string title, string prompt, string value, Func<string, string> validate = null)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var dialog = new InputDialog(title, prompt, value, validate);
            return dialog.ShowModal() == true ? dialog.input.Text : null;
        }
    }
}
