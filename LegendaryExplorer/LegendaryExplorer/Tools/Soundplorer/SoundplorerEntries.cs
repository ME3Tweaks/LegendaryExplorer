using System;
using System.IO;
using FontAwesome5;
using LegendaryExplorer.Misc;
using LegendaryExplorer.Tools.TlkManagerNS;
using LegendaryExplorerCore.Sound.Wwise;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.Unreal.BinaryConverters;
using LegendaryExplorerCore.Audio;
using LegendaryExplorerCore.Sound.ISACT;
using WwiseStream = LegendaryExplorerCore.Unreal.BinaryConverters.WwiseStream;

namespace LegendaryExplorer.Tools.Soundplorer
{
    public class AFCFileEntry(WwiseAfcEntry entry)
    {
        public WwiseAfcEntry Entry { get; } = entry;
        public string AFCPath => Entry.Path;
        public int DataSize => Entry.Size;
        public int Offset => Entry.Offset;
        public EFontAwesomeIcon Icon => EFontAwesomeIcon.Solid_VolumeUp;
        public string SubText => Entry.Info.GetLength().ToString(@"mm\:ss\:fff");
        public string DisplayString => $"AFC Entry @ 0x{Offset:X6}";
    }

    /// <summary>
    /// Wrapper class for a sound sample in ISACT, for play in SoundPanel
    /// </summary>
    public class ISACTFileEntry : NotifyPropertyChangedBase
    {
        public ISACTListBankChunk Entry { get; set; }

        public string TLKString { get; set; }

        private bool _needsLoading;
        public bool NeedsLoading
        {
            get => _needsLoading;
            set => SetProperty(ref _needsLoading, value);
        }

        private EFontAwesomeIcon _icon;
        public EFontAwesomeIcon Icon
        {
            get => _icon;
            set => SetProperty(ref _icon, value);
        }

        private string _timeString;
        public string SubText
        {
            get => _timeString;
            set => SetProperty(ref _timeString, value);
        }

        private string _displayString;
        public string DisplayString
        {
            get => _displayString;
            set => SetProperty(ref _displayString, value);
        }

        public ISACTFileEntry(ISACTListBankChunk entry)
        {
            Entry = entry;
            SubText = "Calculating stream length";
            Icon = EFontAwesomeIcon.Solid_Spinner;
            NeedsLoading = true;
            UpdateDisplay();
        }

        private void UpdateDisplay()
        {
            DisplayString = Entry.TitleInfo.Value;
        }

        public void LoadData()
        {
            // Check if there is TLK string in the export name
            var splits = Entry.TitleInfo.Value.Split('_', ',');
            for (int i = splits.Length - 1; i > 0; i--)
            {
                //backwards is faster
                if (int.TryParse(splits[i], out var parsed))
                {
                    //Lookup TLK
                    // TODO: Get some way of determining ME1/LE1 in isb entry and do it here
                    var data = TLKManagerWPF.GlobalFindStrRefbyID(parsed, MEGame.ME1, null);
                    if (data != "No Data")
                    {
                        TLKString = data;
                    }
                }
            }

            if (Entry.SampleInfo != null)
            {
                SubText = (Entry.SampleInfo.TimeLength / 1000.0f).ToString(@"mm\:ss\:fff");
                ////Debug.WriteLine("getting time for " + Entry.FileName + " Ogg: " + Entry.isOgg);
                //TimeSpan? time = Entry.GetLength();
                //if (time != null)
                //{
                //    //here backslash must be present to tell that parser colon is
                //    //not the part of format, it just a character that we want in output
                //    SubText = time.Value.ToString(@"mm\:ss\:fff");
                //}
                //else
                //{
                //    SubText = "Error getting length, may be unsupported";
                //}
            }
            else
            {
                SubText = "Sound stub only";
            }
            NeedsLoading = false;
            Icon = EFontAwesomeIcon.Solid_VolumeUp;
        }
    }

    /// <summary>
    /// Container for Soundplorer items 
    /// </summary>
    public class SoundplorerExport : NotifyPropertyChangedBase
    {
        public ExportEntry Export { get; set; }
        public bool CanReplaceStream => Export is { ClassName: "WwiseStream", IsDefaultObject: false } &&
                                        WwiseAudio.SupportsReplacement(Export.Game);

        private bool _needsLoading;
        public bool NeedsLoading
        {
            get => _needsLoading;
            set => SetProperty(ref _needsLoading, value);
        }

        private EFontAwesomeIcon _icon;
        public EFontAwesomeIcon Icon
        {
            get => _icon;
            set => SetProperty(ref _icon, value);
        }

        private string _timeString;
        public string SubText
        {
            get => _timeString;
            set => SetProperty(ref _timeString, value);
        }

        private string _displayString;
        public string DisplayString
        {
            get => _displayString;
            set => SetProperty(ref _displayString, value);
        }

        public string _tlkString;
        public string TLKString
        {
            get => _tlkString;
            set => SetProperty(ref _tlkString, value);
        }

        public SoundplorerExport(ExportEntry export)
        {
            Export = export;
            if (Export.ClassName == "WwiseStream")
            {
                SubText = "Calculating stream length";
            }
            else
            {
                SubText = "Calculating number of embedded WEMs";
            }
            Icon = EFontAwesomeIcon.Solid_Spinner;
            NeedsLoading = true;
            UpdateDisplay();
        }

        private void UpdateDisplay()
        {
            int paddingSize = Export.FileRef.ExportCount.ToString().Length;
            DisplayString = $"{Export.UIndex.ToString("d" + paddingSize)}: {Export.ObjectName.Instanced}";
        }

        public void LoadData()
        {
            switch (Export.ClassName)
            {
                case "WwiseStream":
                    {
                        // Check if there is TLK string in the export name
                        var splits = Export.ObjectName.Name.Split('_', ',');
                        for (int i = splits.Length - 1; i > 0; i--)
                        {
                            //backwards is faster
                            if (int.TryParse(splits[i], out var parsed))
                            {
                                //Lookup TLK
                                var data = TLKManagerWPF.GlobalFindStrRefbyID(parsed, Export.FileRef);
                                if (data != "No Data")
                                {
                                    TLKString = data;
                                }
                            }
                        }

                        WwiseStream w = Export.GetBinaryData<WwiseStream>();
                        if (!w.IsPCCStored && w.GetPathToAFC() == "")
                        {
                            //AFC not found.
                            SubText = $"AFC unavailable: {w.Filename}";
                        }
                        else
                        {
                            var length = w.GetAudioInfo()?.GetLength();
                            if (length != null)
                            {
                                //here backslash must be present to tell that parser colon is
                                //not the part of format, it just a character that we want in output
                                SubText = length.Value.ToString(@"mm\:ss\:fff");
                            }
                            else
                            {
                                SubText = "Error getting length, may be unsupported";
                            }
                        }

                        //string afcPath = w.GetPathToAFC();
                        //if (afcPath == "")
                        //{
                        //    SubText = "Could not find AFC";
                        //}
                        //else
                        //{
                        //    TimeSpan? time = w.GetSoundLength();
                        //    if (time != null)
                        //    {
                        //        //here backslash must be present to tell that parser colon is
                        //        //not the part of format, it just a character that we want in output
                        //        SubText = time.Value.ToString(@"mm\:ss\:fff");
                        //    }
                        //    else
                        //    {
                        //        SubText = "Error getting length, may be unsupported";
                        //    }
                        //}
                        NeedsLoading = false;
                        Icon = EFontAwesomeIcon.Solid_VolumeUp;
                        break;
                    }
                case "WwiseBank":
                    {
                        var bank = Export.GetBinaryData<WwiseBank>().Bank;
                        var embeddedFileCount = bank?.EmbeddedFiles.Count ?? 0;
                        SubText = $"{embeddedFileCount} embedded WEM{(embeddedFileCount != 1 ? "s" : "")}";
                        NeedsLoading = false;
                        Icon = EFontAwesomeIcon.Solid_University;
                        break;
                    }
                case "SoundNodeWave":
                    SubText = "";
                    NeedsLoading = false;
                    Icon = EFontAwesomeIcon.Solid_VolumeUp;
                    break;
            }
        }
    }
}
