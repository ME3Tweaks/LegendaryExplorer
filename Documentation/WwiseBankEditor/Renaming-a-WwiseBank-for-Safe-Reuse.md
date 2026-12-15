# Fully Renaming & Re-IDing a WwiseBank for Safe Reuse (LE2 & LE3)

This guide explains how to clone an existing vanilla or donor `WwiseBank` and completely rename and re-ID it — along with all of its internal Wwise objects, embedded WEMs, streaming sources, and paired Unreal Engine `WwiseEvent` and `WwiseStream` exports — so it can be safely reused in your mod without conflicting with vanilla audio.

Unlike earlier workflows, you do **not** need Tajfun's `WwiseBankIDChange.exe`, `Diff results.txt`, Big/Little Endian hex calculators, Binary Interpreter hex editing, or rolling back to older versions of LEX. The **Wwise Bank Editor** performs the entire rename and re-ID atomically for **both LE2 and LE3** and for **both non-conversation banks and conversation banks**.

> **Do you even need to clone a donor bank?**  
> - If you are creating brand-new music, SFX, or ambience from scratch, see [Authoring New Audio (LE2 & LE3)](Authoring-New-Audio-LE2-LE3.md).  
> - If you only want to add new dialogue lines to an **existing** conversation, you no longer need a donor bank! You can add lines directly into the target conversation's `WwiseBank` — see [Redirecting, Replacing, and Adding Audio to Conversations](Conversation-Audio-LE2-LE3.md).  
> - **Cloning & Re-IDing a donor bank is ideal when** you want to reuse a vanilla bank's existing attenuation curves, complex container/RTPC setups, weapon firing structures, dynamic helmet/holocomm FX chains, or a full donor `BioConversation` template.

---

## Why Renaming Package Exports Alone Is Not Enough

In Wwise, renaming a `WwiseBank`, `WwiseEvent`, or `WwiseStream` export in Package Editor only changes Unreal's object name. Inside the binary SoundBank (`BKHD`, `HIRC`, `DIDX`, `STID`), Wwise still identifies the bank, every Event, every Action/Sound/Container, and every embedded or streamed audio clip by **32-bit numeric IDs**.

If two loaded banks share the same Bank ID, Event ID, HIRC ID, or Media Source ID, Wwise will either refuse to load the duplicate, play the wrong sound, or play silence. Re-IDing gives every internal object and media source a guaranteed-unique ID while **preserving all external `Init.bnk` references** (master/category audio buses, RTPCs, switches, states, and dynamic filters such as helmet/holocomm effects).

---

## Workflow A: Any WwiseBank (SFX, Weapons, Ambient, Music, or Standalone Conversation Bank)

This workflow works identically in **LE2** and **LE3** for any `WwiseBank`.

### 1. Clone the Donor Bank into a Temporary Workspace Package

Cloning into a temporary `.pcc` keeps your destination package clean and avoids stray or trashed exports.

1. Open **Package Editor** in Legendary Explorer.
2. Select **File → Create New → New Empty Package**, choose **LE2** or **LE3**, and save it (e.g., `TempWorkspace.pcc`).
3. Open the vanilla package containing the donor `WwiseBank` (or its parent group / `WwiseEvent`s).
4. Drag and drop the `WwiseBank` (and any `WwiseEvent` / `WwiseStream` exports that reference it, or their shared parent Package export) into `TempWorkspace.pcc` and choose **Clone All References**.
   - *Tip:* If a bank's `WwiseEvent` exports are not direct children of the bank, dragging the parent group (such as a weapon's audio package or a conversation's `Audio` / `_S` package) ensures the `WwiseBank`, `WwiseEvent`s, and `WwiseStream`s all come across together.
5. Save `TempWorkspace.pcc` (`Ctrl+S`).

### 2. Run "Rename / Re-ID Bank for Safe Reuse…"

1. Open `TempWorkspace.pcc` in **Tools → Wwise Bank Editor**.
2. Select your donor bank in the **Banks in Package** list on the left.
3. From the top menu bar, click **Bank → Rename / Re-ID Bank for Safe Reuse…**.
4. Configure the dialog:

| Setting | What It Does |
| --- | --- |
| **New Bank Name** | Sets the new bank name (e.g., `Wwise_MOD_CustomRifle` or `mod_custom_conv`). The dialog shows the live **Bank ID** (FNV-1 hash) that will be written to `BKHD.SoundBankId`, `STID`, and the `WwiseBank` export's `Name` and `Id` property. |
| **Re-ID all internal HIRC objects** | Generates fresh unique IDs for all Events, Actions, Sounds, Containers, Actor-Mixers, Music nodes, Attenuations, FX, and internal Buses, and rewrites every internal reference between them. All external `Init.bnk` bus/RTPC/switch IDs are automatically preserved. |
| **Re-ID embedded WEM media** | Generates fresh unique IDs for all embedded audio in `DIDX`/`DATA` and updates every `Sound` and `MusicTrack` `SourceId` pointing to them. |
| **Re-ID streaming WwiseStream sources** | Generates fresh unique `SourceId`s for streamed audio (keeping shared and prefetched stream IDs consistent across the bank) and updates every paired `WwiseStream` export's `Id` property (plus `BankName` in LE2). |
| **Also rename paired WwiseEvent and WwiseStream exports** | Optional batch renamer with **Find & Replace** (e.g., replace `Wpn_AssaultRifle` with `MOD_CustomRifle`) or **Prefix** mode, with a live before/after preview list. When a `WwiseEvent` is renamed and **Re-ID all internal HIRC objects** is enabled, its Wwise Event ID is automatically set to the exact FNV-1 hash of its new name so UE export names and Wwise Event IDs stay 100% aligned. |

5. Click **Rename & Re-ID Bank**.

### 3. Verify, Apply, and Save

1. Check the **Validation** status pill in the toolbar — it should read **`Valid`** (0 errors).
   - You can inspect the updated graph, IDs, and media before committing; if you change your mind, press `Ctrl+Z` (Undo) and nothing in the package is touched.
2. Click **`Apply to Package`**.
   - This atomically writes the re-ID'd `WwiseBank` binary, renames the `WwiseBank` export and updates its `Id`, updates every paired `WwiseEvent` export (`Id` in LE3, binary `WwiseEventID` in LE2, `Relationships.Bank` / `References`, and `WwiseStreams` links, plus optional rename), and updates every paired `WwiseStream` export (`Id`, LE2 `BankName`, plus optional rename).
3. Press **`Ctrl+S`** to save `TempWorkspace.pcc`.

### 4. Replace Any Audio Clips (Optional)

Because all routing, attenuation, volume, and dynamic filters (such as helmet or holocomm FX) live inside the `WwiseBank` hierarchy, you can now swap out any audio clips while keeping every filter intact:

- Open the **Media** tab in the left browser pane of the Wwise Bank Editor.
- For **Embedded WEMs**: Select a WEM and click **Replace** to encode and swap in a new `.wav` (or `.wem`), then click **Apply to Package**.
- For **Package `WwiseStream`s**: Select a stream and click **Replace** to encode a new `.wav` into your mod's `.afc` (or PCC storage) while keeping the stream's newly assigned `Id` intact.
- Double-click any clip to preview it with the built-in audio player.

### 5. Clone into Your Target Mod Package

1. Open `TempWorkspace.pcc` and your destination mod `.pcc` in **Package Editor**.
2. Drag the renamed `WwiseBank` (and its renamed `WwiseEvent` / `WwiseStream` exports, or their parent group) into your destination `.pcc` using **Clone All References**.
3. Save your destination `.pcc` and copy any `.afc` file you created alongside it.

---

## Workflow B: Cloning a Full Donor Conversation (`BioConversation` + `WwiseBank`)

If you are cloning an entire **`BioConversation`** (to reuse its speakers, `FaceFXAnimSet`s, dialogue nodes, camera setups, and `WwiseBank` together):

1. Clone the donor `BioConversation` into a temporary empty workspace `.pcc` using **Clone All References** (same as Step 1 above).
2. In **Package Editor**, enable **Debugging → Experiments**, select the `BioConversation` export, and run **Experiments → Other People's Box of Legos → Clean BioConversation for Cloning**:
   - Enter your new unique conversation name (e.g., `mod_my_conv`).
   - Enter a unique **`ConvResRefID`** (e.g., prepend digits to the original 4-digit ID).
   - Enter a unique **`ConvNodeID`** base range (e.g., an 8-digit number).
   - **Update all audio IDs / Update WwiseBank IDs**:
     - **In LE2**: Choose **No** (the legacy experiment does not update LE2 audio IDs cleanly — you will do it cleanly in Step 3 instead).
     - **In LE3**: You may choose **No** and use Wwise Bank Editor in Step 3 for full control (including batch export renaming and validation), or choose **Yes** if you prefer the experiment to handle LE3 conversation IDs directly.
   - Choose whether to discard unneeded animation/lighting/prop tracks based on your mod's needs.
3. Save the workspace `.pcc`, open it in **Tools → Wwise Bank Editor**, select the conversation's `WwiseBank`, and run **Bank → Rename / Re-ID Bank for Safe Reuse…** (Workflow A, Steps 2–4).
   - *Tip for conversation banks:* If you want to keep existing `VO_<TLK>_m_Play` / `VO_<TLK>_f_Play` event names tied to specific TLK numbers until you reassign them in Dialogue Editor, leave **Also rename paired WwiseEvent and WwiseStream exports** unchecked or only replace the conversation/bank prefix on stream names.
4. Click **Apply to Package**, press **`Ctrl+S`**, and clone the cleaned `BioConversation` (with references) into your target package.
