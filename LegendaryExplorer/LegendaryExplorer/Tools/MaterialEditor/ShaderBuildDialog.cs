using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace LegendaryExplorer.Tools.MaterialEditor;

/// <summary>
/// A modal window that runs a shader build, showing its progress, with a button that cancels it. It closes once the build has finished, failed or
/// been cancelled
/// </summary>
internal sealed class ShaderBuildDialog : Window
{
    private readonly Func<IProgress<string>, CancellationToken, Task> work;
    private readonly CancellationTokenSource cancellation = new();
    private readonly TextBlock message;
    private readonly Button cancel;
    private bool finished;
    private Exception failure;

    private ShaderBuildDialog(string title, Func<IProgress<string>, CancellationToken, Task> work)
    {
        this.work = work;
        Title = title;
        Width = 480;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ShowInTaskbar = false;
        message = new TextBlock { Text = "Starting…", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
        cancel = new Button { Content = "Cancel", Width = 80, HorizontalAlignment = HorizontalAlignment.Right, IsCancel = true };
        cancel.Click += (_, _) => Cancel();
        var panel = new StackPanel { Margin = new Thickness(12) };
        panel.Children.Add(message);
        panel.Children.Add(new ProgressBar { IsIndeterminate = true, Height = 14, Margin = new Thickness(0, 0, 0, 12) });
        panel.Children.Add(cancel);
        Content = panel;
        Loaded += async (_, _) => await RunAsync();
        // (closing it cancels the build, and waits for it)
        Closing += (_, e) =>
        {
            if (finished) return;
            e.Cancel = true;
            Cancel();
        };
    }

    /// <summary>
    /// Runs <paramref name="work"/> while the dialog shows, on the calling (UI) thread, which it awaits. False if it was cancelled; its failure is thrown
    /// </summary>
    public static bool Run(Window owner, string title, Func<IProgress<string>, CancellationToken, Task> work)
    {
        var dialog = new ShaderBuildDialog(title, work) { Owner = owner };
        dialog.ShowDialog();
        // (one the user cancelled: another's cancellation is a failure)
        if (dialog.failure is OperationCanceledException && dialog.cancelled) return false;
        if (dialog.failure is not null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(dialog.failure);
        return true;
    }

    //whether the user cancelled it
    private bool cancelled;

    private void Cancel()
    {
        cancelled = true;
        cancel.IsEnabled = false;
        message.Text = "Cancelling…";
        cancellation.Cancel();
    }

    private async Task RunAsync()
    {
        try
        {
            await work(new Progress<string>(text =>
            {
                if (!cancellation.IsCancellationRequested) message.Text = text;
            }), cancellation.Token);
            if (cancellation.IsCancellationRequested) failure = new OperationCanceledException(cancellation.Token);
        }
        catch (Exception error)
        {
            failure = error;
        }
        finally
        {
            finished = true;
            cancellation.Dispose();
            Close();
        }
    }
}
