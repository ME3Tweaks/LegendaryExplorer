using System.Collections.Generic;
using System.Linq;
using LegendaryExplorerCore.Packages;
using LegendaryExplorerCore.TLK;
using LegendaryExplorerCore.Unreal;

namespace LegendaryExplorer.Tools.AssetDatabase.Scanners
{
    internal class ConversationScanner : AssetScanner
    {
        public ConversationScanner() : base()
        {
        }

        public override void ScanExport(ExportScanInfo e, ConcurrentAssetDB db, AssetDBScanOptions options)
        {
            if (e.IsDefault) return;
            if (e.ClassName == "BioConversation")
            {
                var usage = new ConvoLineUsage(e.FileKey, e.Export.UIndex, e.IsDlc, e.IsMod);
                var linesFound = new HashSet<int>();
                bool IsAmbient = true;

                var speakers = GetSpeakers(e.Export, e.Properties);

                var entryprop = e.Properties.GetProp<ArrayProperty<StructProperty>>("m_EntryList");
                foreach (StructProperty Node in entryprop)
                {
                    int speakerindex = Node.GetProp<IntProperty>("nSpeakerIndex");
                    speakerindex = speakerindex + 2;
                    if (speakerindex < 0 || speakerindex >= speakers.Count)
                        continue;
                    int linestrref = 0;
                    var linestrrefprop = Node.GetProp<StringRefProperty>("srText");
                    if (linestrrefprop != null)
                    {
                        linestrref = linestrrefprop.Value;
                    }

                    var ambientLine = Node.GetProp<BoolProperty>("IsAmbient");
                    if (IsAmbient)
                        IsAmbient = ambientLine;

                    if (linesFound.Add(linestrref))
                    {
                        AddLine(linestrref, speakers[speakerindex], e.ObjectNameInstanced, usage, e.Export.FileRef, db);
                    }
                }

                var replyprop = e.Properties.GetProp<ArrayProperty<StructProperty>>("m_ReplyList");
                if (replyprop != null)
                {
                    foreach (StructProperty Node in replyprop)
                    {
                        int linestrref = 0;
                        var linestrrefprop = Node.GetProp<StringRefProperty>("srText");
                        if (linestrrefprop != null)
                        {
                            linestrref = linestrrefprop.Value;
                        }

                        var ambientLine = Node.GetProp<BoolProperty>("IsAmbient");
                        if (IsAmbient)
                            IsAmbient = ambientLine;

                        if (linesFound.Add(linestrref))
                        {
                            AddLine(linestrref, "Shepard", e.ObjectNameInstanced, usage, e.Export.FileRef, db);
                        }
                    }
                }

                db.GeneratedConvo.TryAdd(e.AssetKey, new Conversation(e.ObjectNameInstanced, IsAmbient));
            }
        }

        private static void AddLine(int strRef, string speaker, string convo, ConvoLineUsage usage, IMEPackage fileref, ConcurrentAssetDB db)
        {
            if (!TryGetGame1TLKLine(strRef, fileref, out string lineText)) return;

            ConvoLine recorded = db.GeneratedLines.GetOrAdd(strRef.ToString(), static (_, sr) => new ConvoLine { StrRef = sr }, strRef);
            lock (recorded)
            {
                if (db.AddUsage(recorded.Usages, usage))
                {
                    recorded.Speaker = speaker;
                    recorded.Line = lineText;
                    recorded.Convo = convo;
                }
            }
        }

        private List<string> GetSpeakers(ExportEntry export, PropertyCollection props)
        {
            var speakers = new List<string> { "Shepard", "Owner" };
            if (!export.Game.IsGame3())
            {
                var s_speakers = props.GetProp<ArrayProperty<StructProperty>>("m_SpeakerList");
                if (s_speakers != null)
                {
                    speakers.AddRange(s_speakers.Select(t => t.GetProp<NameProperty>("sSpeakerTag").ToString()));
                }
            }
            else
            {
                var a_speakers = props.GetProp<ArrayProperty<NameProperty>>("m_aSpeakerList");
                if (a_speakers != null)
                {
                    foreach (NameProperty n in a_speakers)
                    {
                        speakers.Add(n.ToString());
                    }
                }
            }

            return speakers;
        }

        /// <summary>
        /// For ME1/LE1, resolves the TLK string and returns false if the line has no valid text.
        /// For other games, returns true with a null text (resolved later from global TLKs).
        /// </summary>
        private static bool TryGetGame1TLKLine(int strRef, IMEPackage fileref, out string lineText)
        {
            lineText = null;
            if (fileref.Game == MEGame.ME1)
            {
                lineText = ME1TalkFiles.FindDataById(strRef, fileref);
                if (lineText is "No Data" or "\"\"" or "\" \"" or " ")
                    return false;
            }
            else if (fileref.Game == MEGame.LE1)
            {
                lineText = LE1TalkFiles.FindDataById(strRef, fileref);
                if (lineText is "No Data" or "\"\"" or "\" \"" or " ")
                    return false;
            }
            return true;
        }
    }
}
