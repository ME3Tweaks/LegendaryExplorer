using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FontAwesome5;
using LegendaryExplorer.UnrealExtensions;
using ME3Tweaks.Wwiser.Model.Plugins;
using NAudio;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace LegendaryExplorer.Tools.WwiseEditor;

public partial class WwiseImportPreview : UserControl
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private CancellationTokenSource loading;
    private AudioImport import;
    private WaveStream reader;
    private IWavePlayer output;
    private bool updatingPosition;
    private IReadOnlyList<IPluginParams> effect;

    /// <summary>The voice effect chain playback runs through, or null for none. A change stops playback.</summary>
    internal IReadOnlyList<IPluginParams> Effect
    {
        get => effect;
        set
        {
            if (effect == value) return;
            effect = value;
            Stop();
            if (reader != null)
            {
                Status.Visibility = Visibility.Collapsed;
                Player.Visibility = Visibility.Visible;
            }
        }
    }

    internal Func<IWavePlayer> CreateAudioOutput { get; set; } = () => new WaveOutEvent();
    internal event Action Starting;

    public WwiseImportPreview()
    {
        InitializeComponent();
        timer.Tick += (_, _) =>
        {
            if (!Seek.IsMouseCaptureWithin)
            {
                updatingPosition = true;
                Seek.Value = reader.CurrentTime.TotalSeconds;
                updatingPosition = false;
            }
        };
    }

    internal async Task LoadAsync(string path)
    {
        Clear();
        if (string.IsNullOrWhiteSpace(path)) return;

        ShowStatus("Preparing preview…");
        using var request = new CancellationTokenSource();
        loading = request;
        var pending = new AudioImport();
        try
        {
            var wave = await Task.Run(() => pending.OpenPreview(path, request.Token));
            if (request.IsCancellationRequested) return;

            reader = wave;
            Seek.Maximum = wave.TotalTime.TotalSeconds;
            UpdateTime();
            Status.Visibility = Visibility.Collapsed;
            Player.Visibility = Visibility.Visible;
            import = pending;
        }
        catch (Exception ex)
        {
            if (!request.IsCancellationRequested)
                ShowStatus($"Preview unavailable. {ex.Message}");
        }
        finally
        {
            // A new selection or a closed dialog may have superseded this decode.
            if (loading == request) loading = null;
            if (pending != import) pending.Dispose();
        }
    }

    internal void Clear()
    {
        loading?.Cancel();
        Stop();
        reader = null;
        import?.Dispose();
        import = null;
        Visibility = Visibility.Collapsed;
    }

    private void ShowStatus(string message)
    {
        Player.Visibility = Visibility.Collapsed;
        Status.Text = message;
        Status.ToolTip = message;
        Status.Visibility = Visibility.Visible;
        Visibility = Visibility.Visible;
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (timer.IsEnabled)
            {
                output.Pause();
                timer.Stop();
                PlayIcon.Icon = EFontAwesomeIcon.Solid_Play;
                return;
            }

            Starting?.Invoke();
            var editor = Window.GetWindow(this)?.Owner as WwiseEditorWindow;
            editor?.StopAudioPlayback(clearSource: false);
            if (output == null)
            {
                if (reader.Position >= reader.Length) reader.Position = 0;
                var playback = reader.ToPlaybackSamples();
                var samples = new VolumeSampleProvider(effect == null ? playback : playback.WithVoiceEffect(effect));
                samples.Volume = editor?.AudioVolume ?? 0.7f;
                output = CreateAudioOutput();
                output.Init(samples.ToWaveProvider16());
                output.PlaybackStopped += PlaybackStopped;
            }
            output.Play();
            PlayIcon.Icon = EFontAwesomeIcon.Solid_Pause;
            timer.Start();
        }
        catch (Exception ex)
        {
            Stop();
            ShowStatus($"Preview unavailable. {ex.Message}");
        }
    }

    private void PlaybackStopped(object sender, StoppedEventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (sender != output) return;
            Stop();
            if (e.Exception != null) ShowStatus($"Preview unavailable. {e.Exception.Message}");
        });
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => Stop();

    internal void Stop()
    {
        timer.Stop();
        var player = output;
        output = null;
        if (player != null)
        {
            player.PlaybackStopped -= PlaybackStopped;
            try
            {
                player.Stop();
            }
            catch (MmException ex)
            {
                ShowStatus($"Preview unavailable. {ex.Message}");
            }
            finally
            {
                player.Dispose();
            }
        }
        PlayIcon.Icon = EFontAwesomeIcon.Solid_Play;
        Seek.Value = 0;
        if (reader != null) reader.Position = 0;
    }

    private void Seek_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!updatingPosition && reader != null)
            reader.CurrentTime = TimeSpan.FromSeconds(e.NewValue);
        UpdateTime();
    }

    private void UpdateTime()
    {
        static string Format(double seconds)
        {
            seconds = Math.Round(seconds, 1);
            return $"{(int)(seconds / 60)}:{seconds % 60:00.0}";
        }
        TimeText.Text = $"{Format(Seek.Value)} / {Format(Seek.Maximum)}";
    }
}
