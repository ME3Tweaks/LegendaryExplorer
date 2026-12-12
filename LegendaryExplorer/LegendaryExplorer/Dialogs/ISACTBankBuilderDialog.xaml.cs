using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using LegendaryExplorer.Misc;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Sound.ISACT;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using Microsoft.Win32;
using Microsoft.WindowsAPICodePack.Dialogs;
using NAudio.Wave;

namespace LegendaryExplorer.Dialogs;

/// <summary>
/// Selects whether the dialog creates a bank pair or appends to an existing pair.
/// </summary>
public enum ISACTBankBuildMode
{
    /// <summary>Create a new ICB and ISB from source WAV files.</summary>
    Build,
    /// <summary>Append newly compiled content to an existing ICB and ISB.</summary>
    Rebuild
}

/// <summary>
/// Coordinates WAV preparation, ISACT bank compilation, and optional LE1 package installation.
/// </summary>
public partial class ISACTBankBuilderDialog : NotifyPropertyChangedWindowBase
{
    /// <summary>Identifies a BioSoundNodeWaveStreamingData export displayed in the package selector.</summary>
    private sealed record StreamingDataChoice(int UIndex, string DisplayName);

    /// <summary>Pairs an LE localization with the suffix used by LE1 ISACT object and bank names.</summary>
    private sealed record LocalizationChoice(MELocalization Localization, string DisplayName)
    {
        public string Suffix => Localization is MELocalization.None or MELocalization.INT
            ? string.Empty
            : $"_{Localization.ToLocaleString(MEGame.LE1)}";
    }

    /// <summary>Defines filename interpretation and user guidance for an authoring mode.</summary>
    private sealed record AuthoringModeChoice(
        ISACTBankBuilder.AuthoringMode Mode, string DisplayName, string WavTooltip);

    // ES and JA use INT audio in LE1 and therefore have no separate ISACT authoring target.
    private static readonly LocalizationChoice[] Localizations =
    [
        new(MELocalization.INT, "INT"), new(MELocalization.DEU, "DE"),
        new(MELocalization.FRA, "FR"), new(MELocalization.ITA, "IT"),
        new(MELocalization.POL, "PLPC"), new(MELocalization.RUS, "RA")
    ];
    // Each mode applies a different WAV filename-to-Sound Event naming rule.
    private static readonly AuthoringModeChoice[] AuthoringModes =
    [
        new(ISACTBankBuilder.AuthoringMode.Conversation, "BioConversation",
            "Names must end in a numeric string reference, optionally followed by _M or _F."),
        new(ISACTBankBuilder.AuthoringMode.Codex, "Codex",
            "Names use vo_codex_, optionally preceded by an LE1 audio locale such as EN_."),
        new(ISACTBankBuilder.AuthoringMode.Soundset, "Soundset",
            "Names end in a three-letter cue plus two digits; racial abilities use sb + variant + two digits, such as sb100."),
        new(ISACTBankBuilder.AuthoringMode.Music, "Music",
            "The mus_ bank name is required. Each filename becomes a Sound Event; looping is optional.")
    ];

    private readonly ISACTBankBuildMode _mode;
    private CancellationTokenSource _operation;

    /// <summary>
    /// Creates a bank-authoring dialog configured for a new build or an append operation.
    /// </summary>
    /// <param name="mode">Operation exposed by the dialog.</param>
    /// <param name="owner">Window that owns this dialog.</param>
    public ISACTBankBuilderDialog(ISACTBankBuildMode mode, Window owner)
    {
        _mode = mode;
        Owner = owner;
        InitializeComponent();
        LocalizationComboBox.ItemsSource = Localizations;
        LocalizationComboBox.SelectedIndex = 0;
        AuthoringModeComboBox.ItemsSource = AuthoringModes;
        AuthoringModeComboBox.SelectedIndex = 0;

        string defaultBuilder = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            "ISACT", "ISACT SDK", "Win", "Bin", "BankBuilder.exe");
        if (File.Exists(defaultBuilder)) BankBuilderBox.Text = defaultBuilder;

        // Build and rebuild share the form; only rebuild exposes existing-bank inputs.
        bool rebuild = mode == ISACTBankBuildMode.Rebuild;
        ExistingBankPanel.Visibility = rebuild ? Visibility.Visible : Visibility.Collapsed;
        ExistingIcbPanel.Visibility = rebuild ? Visibility.Visible : Visibility.Collapsed;
        BankNameBox.IsEnabled = !rebuild;
        PacketSizeBox.IsEnabled = !rebuild;
        if (rebuild)
            PacketSizeBox.ToolTip = "Uses the existing ISB packet duration when present.";
        DestinationPccBox.TextChanged += (_, _) => SetStreamingDataChoices([]);
        RunButton.Content = rebuild ? "Rebuild" : "Build";
        Title = rebuild ? "Rebuild ISACT Banks" : "Build ISACT Banks";
        DescriptionText.Text = rebuild
            ? "Compile the new WAVs and append them to an existing final ICB/ISB pair. Existing compressed samples are not recompressed."
            : "Build new LE1 ICB/ISB banks from WAV files.";
        SetStreamingDataChoices([]);
    }

    /// <summary>
    /// Selects source WAVs and derives default output and bank names from their folder.
    /// </summary>
    private void BrowseWavFolder_Click(object sender, RoutedEventArgs e)
    {
        string path = SelectFolder("Select the folder containing source WAV files");
        if (path is null) return;
        WavFolderBox.Text = path;
        if (string.IsNullOrWhiteSpace(OutputFolderBox.Text)) OutputFolderBox.Text = Path.Combine(path, "output");
        if (_mode == ISACTBankBuildMode.Build && string.IsNullOrWhiteSpace(BankNameBox.Text))
            BankNameBox.Text = new DirectoryInfo(path).Name;
    }

    /// <summary>Selects the directory that receives the final ICB and ISB.</summary>
    private void BrowseOutputFolder_Click(object sender, RoutedEventArgs e) => SetFolder(OutputFolderBox, "Select the output folder");

    /// <summary>Selects the DLC Content directory that receives an optional ISB copy.</summary>
    private void BrowseDlcContent_Click(object sender, RoutedEventArgs e) => SetFolder(DlcContentBox, "Select DLC_MOD_Example/Content");

    /// <summary>Selects the optional content bank used by a rebuild.</summary>
    private void BrowseExistingIcb_Click(object sender, RoutedEventArgs e) =>
        SetFile(ExistingIcbBox, "ISACT Content Bank (*.icb)|*.icb", "Select the existing ICB");

    /// <summary>
    /// Selects the sample bank used by a rebuild and derives its bank name and localization.
    /// </summary>
    private void BrowseExistingIsb_Click(object sender, RoutedEventArgs e)
    {
        string path = SelectFile("ISACT Sample Bank (*.isb)|*.isb", "Select the existing ISB");
        if (path is null) return;
        ExistingIsbBox.Text = path;
        string isbName = Path.GetFileNameWithoutExtension(path);
        LocalizationChoice localization = Localizations.FirstOrDefault(choice =>
            choice.Suffix.Length > 0 && isbName.EndsWith(choice.Suffix, StringComparison.OrdinalIgnoreCase));
        if (localization is not null)
        {
            BankNameBox.Text = isbName[..^localization.Suffix.Length];
            LocalizationComboBox.SelectedItem = localization;
        }
        else
        {
            BankNameBox.Text = isbName;
            LocalizationComboBox.SelectedIndex = 0;
        }
        if (string.IsNullOrWhiteSpace(OutputFolderBox.Text)) OutputFolderBox.Text = Path.GetDirectoryName(path);
    }

    /// <summary>Selects the external ISACT BankBuilder executable.</summary>
    private void BrowseBankBuilder_Click(object sender, RoutedEventArgs e) =>
        SetFile(BankBuilderBox, "BankBuilder.exe|BankBuilder.exe|Executable (*.exe)|*.exe", "Select BankBuilder.exe");

    /// <summary>
    /// Selects an LE1 package and loads its localization and streaming-data exports.
    /// </summary>
    private void BrowseDestinationPcc_Click(object sender, RoutedEventArgs e)
    {
        string path = SelectFile("Unreal package (*.pcc;*.upk)|*.pcc;*.upk", "Select the destination LE1 package");
        if (path is null) return;
        DestinationPccBox.Text = path;
        try
        {
            LoadStreamingDataChoices(path);
            SelectPackageLocalization(path);
        }
        catch (Exception exception)
        {
            SetStreamingDataChoices([]);
            System.Windows.MessageBox.Show(this, exception.Message, "Could not inspect package",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    /// <summary>
    /// Validates the form, prepares WAV input, builds or appends banks, and installs optional outputs.
    /// </summary>
    private async void Run_Click(object sender, RoutedEventArgs e)
    {
        if (_operation != null) return;
        try
        {
            ValidateInputs();
            _operation = new CancellationTokenSource();
            SetRunning(true, "Preparing WAVs and compiling ISACT banks...");
            string status = await RunOperationAsync(_operation.Token);
            StatusText.Text = status;
            System.Windows.MessageBox.Show(this, "ISACT bank operation completed successfully.", Title,
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "Bank operation cancelled.";
        }
        catch (Exception exception)
        {
            StatusText.Text = exception.Message;
            System.Windows.MessageBox.Show(this, exception.Message, "ISACT bank operation failed",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _operation?.Dispose();
            _operation = null;
            SetRunning(false, StatusText.Text);
        }
    }

    private Task<string> RunOperationAsync(CancellationToken token)
    {
        // Snapshot every WPF value before dispatching file I/O and compilation.
        string wavFolder = WavFolderBox.Text;
        string outputFolder = OutputFolderBox.Text;
        string bankName = BankNameBox.Text;
        string bankBuilder = BankBuilderBox.Text;
        string existingIsb = ExistingIsbBox.Text;
        string existingIcb = ExistingIcbBox.Text;
        string package = DestinationPccBox.Text;
        bool updatePackage = PackageIntegrationCheckBox.IsChecked == true;
        string dlc = CopyIsbCheckBox.IsChecked == true ? DlcContentBox.Text : null;
        bool normalize = NormalizeCheckBox.IsChecked == true;
        int packet = int.Parse(PacketSizeBox.Text, CultureInfo.InvariantCulture);
        float quality = float.Parse(QualityBox.Text, CultureInfo.InvariantCulture);
        int exportIndex = GetSelectedStreamingDataIndex();
        var localization = GetLocalization();
        string sampleName = bankName + GetLocalizationSuffix();
        var mode = GetAuthoringMode();
        bool loop = LoopingMusicQueueCheckBox.IsChecked == true;
        bool rebuild = _mode == ISACTBankBuildMode.Rebuild;

        return Task.Run(async () =>
        {
            string staging = Directory.CreateTempSubdirectory("LEX_ISACT_").FullName;
            try
            {
                if (updatePackage) ISACTBankOutput.EnsurePackageClosed(package);
                string input = PrepareWavInput(wavFolder, normalize, Path.Combine(staging, "wav"), token);
                if (rebuild && string.IsNullOrWhiteSpace(existingIcb))
                {
                    existingIcb = Path.Combine(staging, bankName + ".icb");
                    ExtractEmbeddedIcb(package, exportIndex, existingIsb, existingIcb);
                }

                string built = Path.Combine(staging, "built");
                var result = rebuild
                    ? await ISACTBankBuilder.AppendFinalBanksFromWavFolder(existingIcb, existingIsb, input,
                        built, bankBuilder, packet, quality, cancellationToken: token, authoringMode: mode)
                    : await ISACTBankBuilder.BuildFinalBanksFromWavFolder(input, built, bankName, bankBuilder,
                        packet, quality, cancellationToken: token, sampleBankName: sampleName,
                        authoringMode: mode, createLoopingMusicQueue: loop);

                token.ThrowIfCancellationRequested();
                string icb = Path.Combine(outputFolder, Path.GetFileName(result.ICBPath));
                string isb = Path.Combine(outputFolder, Path.GetFileName(result.ISBPath));
                using var output = new ISACTBankOutput();
                output.AddFile(result.ICBPath, icb);
                output.AddFile(result.ISBPath, isb);
                if (dlc != null)
                {
                    string copy = Path.Combine(dlc, Path.GetFileName(isb));
                    if (!Path.GetFullPath(copy).Equals(Path.GetFullPath(isb), StringComparison.OrdinalIgnoreCase))
                        output.AddFile(result.ISBPath, copy);
                }
                if (updatePackage)
                    InstallStreamingData(output, package, exportIndex, bankName, localization, result.ICBPath, result.ISBPath);
                output.Publish(token);
                return $"Created {result.EventMappings.Count} sound events.\n{icb}\n{isb}";
            }
            finally
            {
                DeleteTemporaryDirectory(staging);
            }
        }, token);
    }

    /// <summary>
    /// Validates fields required by the selected operation and optional installation steps.
    /// </summary>
    private void ValidateInputs()
    {
        if (!Directory.Exists(WavFolderBox.Text)) throw new DirectoryNotFoundException("Select a valid WAV source folder.");
        if (string.IsNullOrWhiteSpace(OutputFolderBox.Text)) throw new InvalidDataException("Select an output folder.");
        if (string.IsNullOrWhiteSpace(BankNameBox.Text)) throw new InvalidDataException("Enter a bank name.");
        if (!File.Exists(BankBuilderBox.Text)) throw new FileNotFoundException("Select BankBuilder.exe.", BankBuilderBox.Text);
        if (!int.TryParse(PacketSizeBox.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int packet) || packet < 0)
            throw new InvalidDataException("Stream packet size must be a non-negative integer.");
        if (!float.TryParse(QualityBox.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out float quality) || !float.IsFinite(quality) || quality is < 0 or > 1)
            throw new InvalidDataException("Vorbis quality must be between 0 and 1.");
        if (_mode == ISACTBankBuildMode.Rebuild && !File.Exists(ExistingIsbBox.Text))
            throw new FileNotFoundException("Select an existing ISB.");
        if (_mode == ISACTBankBuildMode.Rebuild && LoopingMusicQueueCheckBox.IsChecked == true)
            throw new InvalidDataException("Appending to an existing music queue is not yet supported.");
        if (CopyIsbCheckBox.IsChecked == true && string.IsNullOrWhiteSpace(DlcContentBox.Text))
            throw new InvalidDataException("Select the DLC Content folder.");

        // Rebuild without an external ICB must recover the embedded content bank from a package.
        bool packageNeeded = PackageIntegrationCheckBox.IsChecked == true ||
                             (_mode == ISACTBankBuildMode.Rebuild && string.IsNullOrWhiteSpace(ExistingIcbBox.Text));
        if (packageNeeded && !File.Exists(DestinationPccBox.Text))
            throw new FileNotFoundException("Select the package containing the target BioStreamingData.");
        if (packageNeeded && GetPackageLocalization(DestinationPccBox.Text) != GetLocalization())
            throw new InvalidDataException(
                "The selected localisation does not match the destination LOC package.");
        if (packageNeeded && GetSelectedStreamingDataIndex() < 0)
            throw new InvalidDataException("Browse to the package and select a BioStreamingData destination.");
        if (_mode == ISACTBankBuildMode.Rebuild && !string.IsNullOrWhiteSpace(ExistingIcbBox.Text) && !File.Exists(ExistingIcbBox.Text))
            throw new FileNotFoundException("The optional existing ICB could not be found.", ExistingIcbBox.Text);
    }

    /// <summary>
    /// Verifies WAV channel and sample formats and optionally creates temporary PCM16 copies.
    /// </summary>
    private static string PrepareWavInput(string sourceFolder, bool allowNormalisation, string convertedFolder,
        CancellationToken token)
    {
        string[] files = Directory.GetFiles(sourceFolder, "*.wav", SearchOption.TopDirectoryOnly);
        if (files.Length == 0) throw new InvalidDataException("The selected folder contains no WAV files.");

        bool requiresConversion = false;
        foreach (string file in files)
        {
            token.ThrowIfCancellationRequested();
            using var reader = new WaveFileReader(file);
            if (reader.WaveFormat.Channels is not (1 or 2))
                throw new InvalidDataException($"ISACT audio must be mono or stereo: {Path.GetFileName(file)}");
            requiresConversion |= reader.WaveFormat.Encoding != WaveFormatEncoding.Pcm || reader.WaveFormat.BitsPerSample != 16;
        }
        if (!requiresConversion) return sourceFolder;
        if (!allowNormalisation)
            throw new InvalidDataException("One or more WAV files are not signed 16-bit PCM. Enable automatic conversion or clean the sources first.");

        // Converted copies preserve source filenames because event naming is filename-driven.
        Directory.CreateDirectory(convertedFolder);
        foreach (string file in files)
        {
            string destination = Path.Combine(convertedFolder, Path.GetFileName(file));
            token.ThrowIfCancellationRequested();
            using var reader = new WaveFileReader(file);
            if (reader.WaveFormat.Encoding == WaveFormatEncoding.Pcm && reader.WaveFormat.BitsPerSample == 16)
                File.Copy(file, destination);
            else
                WaveFileWriter.CreateWaveFile16(destination, reader.ToSampleProvider());
        }
        return convertedFolder;
    }

    /// <summary>
    /// Loads available BioSoundNodeWaveStreamingData destinations from an LE1 package.
    /// </summary>
    private void LoadStreamingDataChoices(string packagePath)
    {
        using IMEPackage package = MEPackageHandler.OpenMEPackage(packagePath, forceLoadFromDisk: true);
        if (package.Game != MEGame.LE1) throw new InvalidDataException("The selected package is not an LE1 package.");
        var choices = new List<StreamingDataChoice>();
        if (_mode == ISACTBankBuildMode.Build) choices.Add(new StreamingDataChoice(0, "<Create new BioStreamingData>"));
        choices.AddRange(package.Exports.Where(export => export.ClassName == "BioSoundNodeWaveStreamingData")
            .Select(export => new StreamingDataChoice(export.UIndex, DescribeStreamingData(export))));
        SetStreamingDataChoices(choices);
    }

    /// <summary>Selects the authoring localization inferred from the destination package name.</summary>
    private void SelectPackageLocalization(string packagePath)
    {
        MELocalization localization = GetPackageLocalization(packagePath);
        LocalizationComboBox.SelectedItem = Localizations.Single(choice => choice.Localization == localization);
    }

    /// <summary>Returns the localization selected for generated object and sample-bank names.</summary>
    private MELocalization GetLocalization() =>
        (LocalizationComboBox.SelectedItem as LocalizationChoice)?.Localization ?? MELocalization.INT;

    /// <summary>Returns the LE1 suffix used by the selected audio localization.</summary>
    private string GetLocalizationSuffix() =>
        (LocalizationComboBox.SelectedItem as LocalizationChoice)?.Suffix ?? "";

    /// <summary>Returns the filename interpretation selected for source WAVs.</summary>
    private ISACTBankBuilder.AuthoringMode GetAuthoringMode() =>
        (AuthoringModeComboBox.SelectedItem as AuthoringModeChoice)?.Mode
        ?? ISACTBankBuilder.AuthoringMode.Conversation;

    /// <summary>
    /// Updates filename guidance and music-specific options when the authoring mode changes.
    /// </summary>
    private void AuthoringModeComboBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (WavFolderBox is null || AuthoringModeComboBox.SelectedItem is not AuthoringModeChoice choice) return;
        WavFolderBox.ToolTip = choice.WavTooltip;
        LoopingMusicQueueCheckBox.Visibility = choice.Mode == ISACTBankBuilder.AuthoringMode.Music
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (choice.Mode != ISACTBankBuilder.AuthoringMode.Music)
            LoopingMusicQueueCheckBox.IsChecked = false;
        // Shipped LE1 music commonly uses 2000 ms packets instead of the dialogue-oriented default.
        if (choice.Mode == ISACTBankBuilder.AuthoringMode.Music && PacketSizeBox?.Text == "2500")
            PacketSizeBox.Text = "2000";
    }

    /// <summary>Infers an LE localization from a package filename and treats unlocalized files as INT.</summary>
    private static MELocalization GetPackageLocalization(string packagePath)
    {
        MELocalization localization = Path.GetFileNameWithoutExtension(packagePath).GetUnrealLocalization();
        return localization == MELocalization.None ? MELocalization.INT : localization;
    }

    /// <summary>Builds a selector label from an export path and its embedded content-bank title.</summary>
    private static string DescribeStreamingData(ExportEntry export)
    {
        string bankTitle = null;
        try
        {
            bankTitle = export.GetBinaryData<BioSoundNodeWaveStreamingData>().BankPair.ICBBank.BankChunks
                .OfType<TitleBankChunk>().FirstOrDefault()?.Value;
        }
        // Malformed exports remain selectable so validation can report the underlying bank error later.
        catch { }
        return bankTitle is null
            ? $"#{export.UIndex} {export.InstancedFullPath}"
            : $"#{export.UIndex} {export.InstancedFullPath} - {bankTitle}";
    }

    /// <summary>Replaces and initializes the available streaming-data destinations.</summary>
    private void SetStreamingDataChoices(IReadOnlyCollection<StreamingDataChoice> choices)
    {
        StreamingDataComboBox.ItemsSource = choices;
        StreamingDataComboBox.SelectedIndex = choices.Count > 0 ? 0 : -1;
    }

    /// <summary>Returns the selected streaming-data UIndex, or -1 when no destination is selected.</summary>
    private int GetSelectedStreamingDataIndex() =>
        StreamingDataComboBox.SelectedItem is StreamingDataChoice choice ? choice.UIndex : -1;

    /// <summary>
    /// Recovers an embedded ICB after confirming the selected external ISB belongs to the same bank pair.
    /// </summary>
    private static void ExtractEmbeddedIcb(
        string packagePath, int streamingDataUIndex, string existingIsbPath, string outputPath)
    {
        using IMEPackage package = MEPackageHandler.OpenMEPackage(packagePath, forceLoadFromDisk: true);
        ExportEntry streamingData = GetStreamingDataExport(package, streamingDataUIndex);
        string embeddedIsbTitle = streamingData.GetBinaryData<BioSoundNodeWaveStreamingData>().BankPair.ISBBank.BankChunks
            .OfType<TitleBankChunk>().FirstOrDefault()?.Value;
        string externalIsbTitle = ISACTHelper.ReadSampleBankTitle(existingIsbPath);
        if (!string.Equals(embeddedIsbTitle, externalIsbTitle, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                $"The selected BioStreamingData references '{embeddedIsbTitle}', but the existing ISB is '{externalIsbTitle}'.");
        ISACTHelper.ExportStreamingDataContentBank(streamingData, outputPath);
    }

    /// <summary>
    /// Updates a selected export or creates one under the localized DVDStreamingAudioData package.
    /// </summary>
    private static void InstallStreamingData(
        ISACTBankOutput output, string destinationPath, int streamingDataUIndex, string bankName, MELocalization localization,
        string icbPath, string isbPath)
    {
        ISACTBankOutput.EnsurePackageClosed(destinationPath);
        using IMEPackage destination = MEPackageHandler.OpenMEPackage(destinationPath, forceLoadFromDisk: true);
        if (destination.Game != MEGame.LE1)
            throw new InvalidDataException("BioSoundNodeWaveStreamingData generation is only supported for LE1 packages.");

        if (streamingDataUIndex > 0)
        {
            var export = GetStreamingDataExport(destination, streamingDataUIndex);
            string embedded = export.GetBinaryData<BioSoundNodeWaveStreamingData>().BankPair.ISBBank.BankChunks
                .OfType<TitleBankChunk>().SingleOrDefault()?.Value;
            string external = ISACTHelper.ReadSampleBankTitle(isbPath);
            if (!string.Equals(embedded, external, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"The selected export references '{embedded}', not '{external}'.");
            ISACTHelper.GenerateSoundNodeWaveStreamingDataCS(export, icbPath, isbPath);
        }
        else
            ISACTHelper.CreateSoundNodeWaveStreamingData(destination, bankName, icbPath, isbPath, localization);
        output.AddPackage(destination);
    }

    /// <summary>Resolves and validates a BioSoundNodeWaveStreamingData export by UIndex.</summary>
    private static ExportEntry GetStreamingDataExport(IMEPackage package, int uIndex)
    {
        if (!package.TryGetUExport(uIndex, out ExportEntry export) || export.ClassName != "BioSoundNodeWaveStreamingData")
            throw new InvalidDataException($"Export #{uIndex} is not BioSoundNodeWaveStreamingData.");
        return export;
    }

    /// <summary>Updates command availability, progress visibility, and operation status.</summary>
    private void SetRunning(bool running, string status)
    {
        foreach (UIElement child in FormGrid.Children)
            if (child != Actions && child != Progress && child != StatusText)
                child.IsEnabled = !running;
        PacketSizeBox.IsEnabled = !running && _mode == ISACTBankBuildMode.Build;
        CancelButton.IsEnabled = true;
        RunButton.IsEnabled = !running;
        Progress.Visibility = running ? Visibility.Visible : Visibility.Collapsed;
        StatusText.Text = status;
    }

    private void Cancel_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_operation != null)
        {
            e.Cancel = true;
            CancelButton.IsEnabled = false;
            StatusText.Text = "Cancelling...";
            _operation.Cancel();
        }
        base.OnClosing(e);
    }

    /// <summary>Displays an owned folder picker and returns the selected path.</summary>
    private string SelectFolder(string title)
    {
        var dialog = new CommonOpenFileDialog(title) { IsFolderPicker = true };
        return dialog.ShowDialog(this) == CommonFileDialogResult.Ok ? dialog.FileName : null;
    }

    /// <summary>Displays a file picker and returns the selected path.</summary>
    private static string SelectFile(string filter, string title)
    {
        var dialog = new OpenFileDialog { Filter = filter, Title = title, CheckFileExists = true };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    /// <summary>Copies a selected folder path into a form field.</summary>
    private void SetFolder(System.Windows.Controls.TextBox target, string title)
    {
        string path = SelectFolder(title);
        if (path is not null) target.Text = path;
    }

    /// <summary>Copies a selected file path into a form field.</summary>
    private static void SetFile(System.Windows.Controls.TextBox target, string filter, string title)
    {
        string path = SelectFile(filter, title);
        if (path is not null) target.Text = path;
    }

    /// <summary>Best-effort cleanup for temporary WAV and extracted-bank directories.</summary>
    private static void DeleteTemporaryDirectory(string path)
    {
        if (path is null || !Directory.Exists(path)) return;
        try { Directory.Delete(path, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
