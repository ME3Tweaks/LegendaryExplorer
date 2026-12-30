using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using BinarySerialization;
using ME3Tweaks.Wwiser;
using ME3Tweaks.Wwiser.Formats;
using ME3Tweaks.Wwiser.Model;
using ME3Tweaks.Wwiser.Model.Action;
using ME3Tweaks.Wwiser.Model.Action.Specific;
using ME3Tweaks.Wwiser.Model.Hierarchy;
using ME3Tweaks.Wwiser.Model.Hierarchy.Enums;
using ME3Tweaks.Wwiser.Model.ParameterNode;
using ME3Tweaks.Wwiser.Model.Plugins;
using ME3Tweaks.Wwiser.Model.RTPC;
using Action = ME3Tweaks.Wwiser.Model.Hierarchy.Action;
using WwiserSound = ME3Tweaks.Wwiser.Model.Hierarchy.Sound;
using SpecificAction = ME3Tweaks.Wwiser.Model.Action.Specific.Action;

namespace LegendaryExplorerCore.Sound.Wwise;

/// <summary>
/// The scope in the low byte of a v134 action type: the target only or every object (All), optionally
/// excluding listed objects (AllExcept), either for the triggering game object or globally.
/// </summary>
public enum WwiseActionScope
{
    GameObject,          // 0x03
    Global,              // 0x02
    All,                 // 0x04
    AllOnGameObject,     // 0x05
    AllExcept,           // 0x08
    AllExceptOnGameObject // 0x09
}

/// <summary>
/// Factory and cloning helpers for creating valid LE2/LE3 (Wwise v134) WwiseBank and HIRC objects.
/// </summary>
public static class WwiseBankFactory
{
    public const uint LEWwiseVersion = 134;
    public const uint LEProjectId = 7572;
    public const uint VorbisPluginId = 0x00040001; // Company=0, Type=1 (Codec), Id=4 (Vorbis)
    public const uint MasterAudioBusId = 3803692087; // FNV-1("master audio bus")
    public const uint DefaultLanguageHash = 393239870; // FNV-1("sfx")
    public const uint EntryCueMarkerId = 43573010; // FNV-1("entry cue")
    public const uint ExitCueMarkerId = 1539036744; // FNV-1("exit cue")

    public static ME3Tweaks.Wwiser.WwiseBank CreateEmptyBank(string bankName, uint version = LEWwiseVersion, uint languageHash = DefaultLanguageHash)
    {
        uint bankId = string.IsNullOrWhiteSpace(bankName) ? GenerateRandomId() : WwiseHelper.GetId(bankName);
        return new ME3Tweaks.Wwiser.WwiseBank
        {
            BKHD = new BankHeaderChunk
            {
                BankGeneratorVersion = version,
                SoundBankId = bankId,
                LanguageIdStringHash = languageHash,
                ProjectId = version == LEWwiseVersion ? LEProjectId : 0
            },
            HIRC = new HierarchyChunk { Items = [] },
            EmbeddedFiles = []
        };
    }

    public static uint GenerateUniqueId(ME3Tweaks.Wwiser.WwiseBank bank)
    {
        var used = new HashSet<uint>();
        if (bank?.HIRC?.Items != null)
        {
            foreach (var item in bank.HIRC.Items)
            {
                used.Add(item.Item.Id);
                foreach (var source in WwiseBankOperations.GetMediaSources(item.Item))
                    used.Add(source.MediaInformation.SourceId);
            }
        }
        if (bank?.EmbeddedFiles != null)
        {
            foreach (var file in bank.EmbeddedFiles)
                used.Add(file.Id);
        }
        return GenerateUniqueId(used);
    }

    public static uint GenerateUniqueId(ISet<uint> used)
    {
        uint id;
        do
        {
            id = GenerateRandomId();
        } while (id == 0 || id == uint.MaxValue || !used.Add(id));
        return id;
    }

    private static uint GenerateRandomId()
    {
        // Stay in a clean non-zero positive 32-bit range matching Wwise authored short IDs.
        return (uint)Random.Shared.Next(100000, int.MaxValue);
    }

    public static HircItemContainer Wrap(HircItem item) => new()
    {
        Type = new HircSmartType { Value = item.HircType },
        Item = item
    };

    public static HircItemContainer CreateItem(HircType type, uint id, uint parentId = 0, uint overrideBusId = 0)
    {
        return type switch
        {
            HircType.Event => CreateEvent(id),
            HircType.Action => CreateAction(id, ActionTypeValue.Play, 0),
            HircType.Sound => CreateSound(id, 0, StreamType.StreamTypeInner.DataBnk, 0, parentId, overrideBusId),
            HircType.RandomSequenceContainer => CreateRandSeqContainer(id, parentId, overrideBusId),
            HircType.SwitchContainer => CreateSwitchContainer(id, parentId, overrideBusId),
            HircType.ActorMixer => CreateActorMixer(id, parentId, overrideBusId),
            HircType.LayerContainer => CreateLayerContainer(id, parentId, overrideBusId),
            HircType.Attenuation => CreateAttenuation(id),
            HircType.State => CreateState(id),
            HircType.Bus => CreateBus(id, parentId == 0 ? MasterAudioBusId : parentId, isAux: false),
            HircType.AuxiliaryBus => CreateBus(id, parentId == 0 ? MasterAudioBusId : parentId, isAux: true),
            HircType.MusicTrack => CreateMusicTrack(id, 0, StreamType.StreamTypeInner.Streaming, 0, 0, parentId),
            HircType.MusicSegment => CreateMusicSegment(id, 10000.0, parentId),
            HircType.MusicRandomSequence => CreateMusicRandomSequence(id, parentId),
            HircType.MusicSwitch => CreateMusicSwitch(id, parentId),
            HircType.FxShareSet => Wrap(new FxShareSet { Id = id, Plugin = new Plugin() }),
            HircType.FxCustom => Wrap(new FxCustom { Id = id, Plugin = new Plugin() }),
            _ => throw new NotSupportedException($"Creating HIRC objects of type {type} is not supported.")
        };
    }

    public static HircItemContainer CreateEvent(uint id, params uint[] actionIds)
    {
        var ev = new Event
        {
            Id = id,
            ActionIds = actionIds.ToList()
        };
        return Wrap(ev);
    }

    public static HircItemContainer CreateAction(uint id, ActionTypeValue type, uint targetId,
        WwiseActionScope scope = WwiseActionScope.GameObject, uint bankId = 0)
    {
        var action = new Action
        {
            Id = id,
            Type = new ActionType
            {
                Value = type,
                Data = ScopeToFlags(scope)
            },
            TargetId = targetId,
            ActionParams = CreateActionParamsForType(type),
            BankData = new ActionBankData { BankId = bankId }
        };
        return Wrap(action);
    }

    // Wwiser reads the on-disk element bit (0x02) as Unk4 (0x10), so 0x03 and 0x02 appear here as 0x11 and 0x10.
    // Bit 0x01 scopes to the game object; 0x04 means all objects, 0x08 all except listed ones.
    public static ActionFlagsUnk ScopeToFlags(WwiseActionScope scope) => scope switch
    {
        WwiseActionScope.GameObject => ActionFlagsUnk.Unk4 | ActionFlagsUnk.Unk0,
        WwiseActionScope.Global => ActionFlagsUnk.Unk4,
        WwiseActionScope.All => (ActionFlagsUnk)0x04,
        WwiseActionScope.AllOnGameObject => (ActionFlagsUnk)0x05,
        WwiseActionScope.AllExcept => (ActionFlagsUnk)0x08,
        WwiseActionScope.AllExceptOnGameObject => (ActionFlagsUnk)0x09,
        _ => ActionFlagsUnk.Unk4 | ActionFlagsUnk.Unk0
    };

    public static WwiseActionScope FlagsToScope(ActionFlagsUnk flags)
    {
        bool onGameObject = flags.HasFlag(ActionFlagsUnk.Unk0);
        return ((byte)flags & 0x0C) switch
        {
            0x08 => onGameObject ? WwiseActionScope.AllExceptOnGameObject : WwiseActionScope.AllExcept,
            0x04 => onGameObject ? WwiseActionScope.AllOnGameObject : WwiseActionScope.All,
            _ => onGameObject ? WwiseActionScope.GameObject : WwiseActionScope.Global
        };
    }

    public static IActionParams CreateActionParamsForType(ActionTypeValue type) => type switch
    {
        ActionTypeValue.SetState => new SetState(),
        ActionTypeValue.SetSwitch => new SetSwitch(),
        ActionTypeValue.SetRTPC => new SetRTPC(),
        ActionTypeValue.SetFX1 or ActionTypeValue.SetFX2 => new SetFX(),
        ActionTypeValue.BypassFX1 or ActionTypeValue.BypassFX2 or ActionTypeValue.BypassFX3
            or ActionTypeValue.BypassFX4 or ActionTypeValue.BypassFX5 or ActionTypeValue.BypassFX6
            or ActionTypeValue.BypassFX7 => new BypassFX(),
        ActionTypeValue.Seek => new Seek(),
        ActionTypeValue.Release or ActionTypeValue.PlayEvent or ActionTypeValue.Duck
            or ActionTypeValue.Break or ActionTypeValue.Trigger
            or (>= ActionTypeValue.Event1 and <= ActionTypeValue.Event3) => new Empty(),
        ActionTypeValue.UseState1 or ActionTypeValue.UseState2 => new UseState { SpecificParams = new SpecificAction() },
        _ => new Active
        {
            CurveInterpolation = CurveInterpolation.Linear,
            SpecificParams = CreateSpecificParamsForType(type)
        }
    };

    public static ISpecificParams CreateSpecificParamsForType(ActionTypeValue type) => type switch
    {
        ActionTypeValue.Stop or ActionTypeValue.Pause or ActionTypeValue.Resume => new PauseResume(),
        (>= ActionTypeValue.SetPitch1 and <= ActionTypeValue.SetLPF2)
            or ActionTypeValue.SetHPF1 or ActionTypeValue.SetHPF2 => new SetAkProp(),
        ActionTypeValue.SetGameParameter1 or ActionTypeValue.SetGameParameter2 => new SetGameParameter(),
        ActionTypeValue.ResetPlaylist => new ResetPlaylist(),
        _ => new SpecificAction()
    };

    public static HircItemContainer CreateSound(uint id, uint sourceId, StreamType.StreamTypeInner streamType,
        uint inMemoryMediaSize, uint parentId = 0, uint overrideBusId = 0)
    {
        var sound = new WwiserSound
        {
            Id = id,
            BankSourceData = CreateMediaSource(sourceId, streamType, inMemoryMediaSize),
            NodeBaseParameters = CreateDefaultNodeBaseParameters(parentId, overrideBusId)
        };
        return Wrap(sound);
    }

    public static HircItemContainer CreateRandSeqContainer(uint id, uint parentId = 0, uint overrideBusId = 0)
    {
        var c = new RandSeqContainer
        {
            Id = id,
            NodeBaseParameters = CreateDefaultNodeBaseParameters(parentId, overrideBusId),
            LoopCount = 1,
            AvoidRepeatCount = 1,
            TransitionMode = TransitionMode.Disabled,
            RandomMode = RandomMode.Shuffle,
            Mode = ContainerMode.Random,
            RanSeqFlags = new RanSeqFlags { ResetPlayListAtEachPlay = true }
        };
        return Wrap(c);
    }

    public static HircItemContainer CreateSwitchContainer(uint id, uint parentId = 0, uint overrideBusId = 0)
    {
        var c = new SwitchContainer
        {
            Id = id,
            NodeBaseParameters = CreateDefaultNodeBaseParameters(parentId, overrideBusId),
            GroupType = new GroupType { Value = GroupType.GroupTypeInner.Switch }
        };
        return Wrap(c);
    }

    public static HircItemContainer CreateActorMixer(uint id, uint parentId = 0, uint overrideBusId = 0)
    {
        var c = new ActorMixer
        {
            Id = id,
            NodeBaseParameters = CreateDefaultNodeBaseParameters(parentId, overrideBusId)
        };
        return Wrap(c);
    }

    public static HircItemContainer CreateLayerContainer(uint id, uint parentId = 0, uint overrideBusId = 0)
    {
        var c = new LayerContainer
        {
            Id = id,
            NodeBaseParameters = CreateDefaultNodeBaseParameters(parentId, overrideBusId)
        };
        return Wrap(c);
    }

    public static HircItemContainer CreateAttenuation(uint id)
    {
        var att = new Attenuation { Id = id };
        Array.Fill(att.CurveToUse.CurveMap, (sbyte)-1);
        att.CurveToUse.CurveMap[0] = 0; // Volume Dry uses Curve 0
        att.Curves.Add(new RtpcConversionTable
        {
            Scaling = new CurveScaling { Value = CurveScaling.CurveScalingInner.None },
            Graph =
            [
                new RtpcGraphItem { From = 0f, To = 0f, Interp = CurveInterpolation.Linear },
                new RtpcGraphItem { From = 100f, To = -200f, Interp = CurveInterpolation.Linear }
            ]
        });
        return Wrap(att);
    }

    public static HircItemContainer CreateState(uint id) => Wrap(new State { Id = id });

    public static HircItemContainer CreateBus(uint id, uint parentBusId = MasterAudioBusId, bool isAux = false)
    {
        Bus bus = isAux ? new AuxiliaryBus() : new Bus();
        bus.Id = id;
        bus.OverrideBusId = parentBusId;
        bus.MaxDuckVolume = -96.3f;
        bus.RecoveryTime = 1000;
        return Wrap(bus);
    }

    public static BankSourceData CreateMediaSource(uint sourceId,
        StreamType.StreamTypeInner streamType = StreamType.StreamTypeInner.Streaming,
        uint inMemoryMediaSize = 0) => new()
    {
        Plugin = new Plugin { PluginId = VorbisPluginId },
        StreamType = new StreamType { Value = streamType },
        MediaInformation = new MediaInformation
        {
            SourceId = sourceId,
            // LE2/LE3 v134 use the stream type alone, even for full-length prefetches.
            InMemoryMediaSize = inMemoryMediaSize
        }
    };

    public static HircItemContainer CreateMusicTrack(uint id, uint sourceId = 0,
        StreamType.StreamTypeInner streamType = StreamType.StreamTypeInner.Streaming,
        uint inMemoryMediaSize = 0, double durationMs = 0, uint parentId = 0)
    {
        var track = new MusicTrack
        {
            Id = id,
            NodeBaseParameters = CreateDefaultNodeBaseParameters(parentId, 0),
            LookAheadTime = 100
        };
        if (sourceId != 0)
        {
            track.Sources.Add(CreateMediaSource(sourceId, streamType, inMemoryMediaSize));
            track.Playlist.Add(new MusicTrackPlaylistItem
            {
                TrackId = 0,
                SourceId = sourceId,
                SrcDuration = durationMs
            });
            track.NumSubTrack = 1;
        }
        return Wrap(track);
    }

    public static HircItemContainer CreateMusicSegment(uint id, double durationMs = 10000.0, uint parentId = 0)
    {
        var seg = new MusicSegment
        {
            Id = id,
            Duration = durationMs,
            Markers =
            [
                new MusicMarker { Id = EntryCueMarkerId, Position = 0.0, Name = "" },
                new MusicMarker { Id = ExitCueMarkerId, Position = durationMs, Name = "" }
            ]
        };
        seg.NodeBaseParameters = CreateDefaultNodeBaseParameters(parentId, 0);
        return Wrap(seg);
    }

    public static HircItemContainer CreateMusicRandomSequence(uint id, uint parentId = 0)
    {
        var mrs = new MusicRandomSequence { Id = id };
        mrs.NodeBaseParameters = CreateDefaultNodeBaseParameters(parentId, 0);
        mrs.MusicTransNodeParams.Rules.Add(CreateDefaultMusicTransitionRule());
        return Wrap(mrs);
    }

    public static HircItemContainer CreateMusicSwitch(uint id, uint parentId = 0)
    {
        var ms = new MusicSwitch
        {
            Id = id,
            IsContinuePlayback = true,
            DecisionTree = [new MusicDecisionTreeNode { Key = 0, AudioNodeIdOrChildren = 0, Weight = 50, Probability = 100 }]
        };
        ms.NodeBaseParameters = CreateDefaultNodeBaseParameters(parentId, 0);
        ms.MusicTransNodeParams.Rules.Add(CreateDefaultMusicTransitionRule());
        return Wrap(ms);
    }

    public static MusicTransitionRule CreateDefaultMusicTransitionRule() => new()
    {
        SrcIds = [uint.MaxValue],
        DstIds = [uint.MaxValue],
        SrcRule = new MusicTransSrcRule { FadeCurve = 4, SyncType = 7 },
        DstRule = new MusicTransDstRule { FadeCurve = 4 }
    };

    public static NodeBaseParameters CreateDefaultNodeBaseParameters(uint parentId, uint overrideBusId) => new()
    {
        DirectParentId = parentId,
        OverrideBusId = overrideBusId,
        AdvSettingsParams = new AdvSettingsParams
        {
            QueueBehavior = AdvSettingsParams.VirtualQueueBehavior.FromBeginning,
            ThresholdBehavior = AdvSettingsParams.BelowThresholdBehavior.ContinueToPlay
        }
    };

    /// <summary>
    /// Deep-clones a single HircItemContainer via Wwiser BinarySerializer so every nested collection and field is isolated.
    /// </summary>
    public static HircItemContainer DeepCloneHircItem(HircItemContainer source, uint version = LEWwiseVersion, bool useFeedback = false)
    {
        var serializer = new BinarySerializer();
        var context = new BankSerializationContext(version, false, useFeedback);
        using var ms = new MemoryStream();
        serializer.Serialize(ms, source, context);
        ms.Position = 0;
        return serializer.Deserialize<HircItemContainer>(ms, context);
    }

    /// <summary>
    /// Deep-clones an entire WwiseBank. Embedded media byte arrays are shared by reference (copy-on-write) for fast Undo/Redo snapshots.
    /// </summary>
    public static ME3Tweaks.Wwiser.WwiseBank DeepCloneBank(ME3Tweaks.Wwiser.WwiseBank source)
    {
        // Temporarily detach EmbeddedFiles so cloning doesn't copy megabytes of WEM audio on every HIRC edit.
        var savedMedia = source.EmbeddedFiles;
        try
        {
            source.EmbeddedFiles = [];
            using var ms = new MemoryStream();
            WwiseBankParser.Serialize(source, ms);
            ms.Position = 0;
            var clone = WwiseBankParser.Deserialize(ms);
            clone.EmbeddedFiles = savedMedia.Select(f => new EmbeddedFile { Id = f.Id, Data = f.Data }).ToList();
            return clone;
        }
        finally
        {
            source.EmbeddedFiles = savedMedia;
        }
    }
}
