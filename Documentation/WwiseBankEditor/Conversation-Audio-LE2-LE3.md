# Mass Effect 2 & 3 (LE): Redirecting, Replacing, and Adding Audio to Conversations

This guide covers all workflows for replacing existing dialogue lines, adding brand-new NPC or Shepard dialogue lines, and wiring those lines into conversations in **Mass Effect 2 (Legendary Edition)** and **Mass Effect 3 (Legendary Edition)**.

With Legendary Explorer's **Wwise Bank Editor**, you can now edit existing vanilla conversation `WwiseBank`s directly — meaning you can add new dialogue lines straight into an existing conversation bank (automatically inheriting its `ActorMixer`, output bus, and helmet/holocomm filters) without needing the Wwise Authoring Tool, hex editing, or a donor conversation.

> **Supported Games:** Mass Effect 2 (LE) and Mass Effect 3 (LE).  
> ME1 uses ISACT/XACT (not Wwise), and Original Trilogy ME2/ME3 cannot author or edit Wwise banks with this workflow (OT ME2 only supports FOVOs for existing conversations).

---

## How Conversation Audio Works in LE2 & LE3

Every spoken dialogue line relies on three Unreal export types plus an `.afc` audio cache:

- **`.afc` (Audio File Cache)**: Stores the raw Wwise Vorbis audio data for streamed dialogue lines.
- **`WwiseStream`**: Unreal export pointing to an audio clip inside an `.afc` (or stored inside the `.pcc`).
  - **Male / Female Rule**: M/F always refers to **Shepard's gender**, not the speaker's gender!
  - **Non-Shepard characters (NPCs)** have **1 `WwiseStream`** (`_m_wav`) triggered by *both* the Male and Female events.
  - **Shepard** has **2 `WwiseStream`s** (`_m_wav` and `_f_wav`) — one for Male Shepard and one for Female Shepard.
- **`WwiseEvent`**: Triggers a line to play. Every dialogue line has a **pair** of localized events (`IsLocalised = True`):
  - `VO_<TLK>_m_Play` (Male Shepard playthrough)
  - `VO_<TLK>_f_Play` (Female Shepard playthrough)
- **`WwiseBank`**: The SoundBank that connects each `WwiseEvent` → `Action` → `Sound` → `WwiseStream`, and controls volume, `ActorMixer` hierarchy, output bus, RTPCs, and dynamic FX (such as helmet or holocomm filters).

**Package Layout Differences (handled automatically by Wwise Bank Editor):**
- **LE2**: Bank, `WwiseEvent`s, and `WwiseStream`s live under `<conv>_S` (e.g., `bioa_…_S`). Each `WwiseStream` also sets `BankName` to the bank's name.
- **LE3**: Bank and `WwiseEvent`s live under `<conv>_d.Audio`, while `WwiseStream`s live under the `<conv>_d.Audio.Int` sub-package.

---

## Choosing the Right Approach

| Goal | Recommended Approach |
| --- | --- |
| **Replace an existing line's audio** (keeping the same TLK / dialogue node) | **[Option 1: Replace Audio In-Place](#option-1-replacing-an-existing-dialogue-line-in-place)** — swap the `.wav` directly in the Wwise Bank Editor **Media** tab. |
| **Add new dialogue lines to an existing vanilla conversation** | **[Option 2: Add Lines Directly to the Existing Conversation Bank](#option-2-adding-new-dialogue-lines-directly-to-an-existing-conversation-bank)** *(Recommended)* — uses **Bank → Add Conversation Dialogue Line (M/F)…** inside the target conversation's own `WwiseBank`, inheriting its buses and helmet/holocomm filters with zero donor bloat. |
| **Build a brand-new conversation from scratch, or use a FOVO** | **[Option 3: Fresh Bank or Cloned Donor Conversation](#option-3-using-a-fresh-bank-or-cloned-donor-conversation)** — create a new bank or clone & re-ID a donor conversation. |

---

## Part 1: Adding or Replacing Audio

### Option 1: Replacing an Existing Dialogue Line In-Place

If you simply want to replace what a character says on an existing line:

1. Open the conversation's `_LOC_INT.pcc` (or conversation `.pcc`) in **Tools → Wwise Bank Editor** and select the conversation's `WwiseBank`.
2. Switch to the **Media** tab in the left pane and look under **Referenced Package WwiseStreams**.
   - Find the stream matching your line's TLK number (double-click any stream to preview it with the built-in audio player).
   - Remember: NPCs have only the `_m_wav` stream; Shepard has both `_m_wav` and `_f_wav` streams (replace both for Shepard).
3. Select the `WwiseStream` and click **`Replace`**.
4. Browse to your replacement `.wav`, set **Sample Rate** (e.g. `24000 Hz` or `48000 Hz`), choose **External AFC WwiseStream**, and enter your **mod's custom `.afc` name** (e.g. `DLC_MOD_MyMod_Int` — never overwrite vanilla `.afc` files!).
5. Click **Import**, then press **`Ctrl+S`** to save the `.pcc`.
   - The stream's `Id` is preserved automatically, so the bank, `WwiseEvent`s, and FaceFX continue working with zero extra steps. Remember to ship your `.afc` file with your mod.

*(You can also still replace existing streams via Sound Explorer from Dialogue Editor's Assets tab if you prefer.)*

---

### Option 2: Adding New Dialogue Lines Directly to an Existing Conversation Bank

This is the cleanest way to add new lines to an existing conversation in LE2 or LE3 — no donor conversation, no separate Wwise bank, and no hex editing required.

1. Open the conversation's `_LOC_INT.pcc` (or `.pcc` containing the conversation's `WwiseBank`) in **Tools → Wwise Bank Editor**.
2. Select the target conversation's **`WwiseBank`** in the left bank list.
3. Click **Bank → Add Conversation Dialogue Line (M/F)…**.
4. Fill in the **Add Conversation Dialogue Line (M/F Pair)** dialog:
   - **TLK StringRef**: Enter the numeric TLK ID for your new line from your mod's TLK file (e.g., `12345678`).
     - The dialog automatically previews **`VO_<TLK>_m_Play`** and **`VO_<TLK>_f_Play`** along with their exact FNV-1 hashes.
   - **Speaker Tag**: Short speaker label for the `WwiseStream` export name (e.g., `hench_garrus`, `player`, `npc_officer`).
   - **Speaker Type**:
     - **`Non-Shepard / NPC`** *(1 audio file shared by M & F events)*: Select one `.wav` file. Both `VO_<TLK>_m_Play` and `VO_<TLK>_f_Play` will trigger this single `WwiseStream`.
     - **`Shepard`** *(Separate Male & Female audio files)*: Select both the **Male Shepard `.wav`** and **Female Shepard `.wav`**. Two separate `WwiseStream` exports and `Sound` nodes are created.
   - **Template Sound (Inherit Actor-Mixer, Bus & FX)**: Choose an existing dialogue `Sound` in this bank (preferably one spoken by the same speaker or under the same environmental filter).
     - Cloning from a template Sound automatically copies its parent `ActorMixer`, output bus, RTPCs, and dynamic FX (such as helmet or holocomm filters) onto your new line!
     - Leave at `(None — create clean Sound)` if you want a plain Sound node with only an explicit Output Bus override.
   - **Output Bus Override**: Leave at `(Inherit from Template / Parent)` when using a template, or choose a specific dialogue bus if needed.
   - **Volume (dB)**: Keep at `0` to match the template's existing volume, or enter a dB offset if needed.
   - **Sample Rate**: Choose `24000 Hz` (vanilla dialogue standard) or `48000 Hz`.
   - **Storage & AFC**: Choose **External AFC WwiseStream** and enter **your mod's custom AFC name** (e.g., `DLC_MOD_MyMod_Int`). *(Avoid writing into vanilla BioWare `.afc` files so your mod remains self-contained and compatible with other mods.)*
   - **Create paired UE WwiseStream & WwiseEvent exports (`IsLocalised = True`)**: Keep checked!
5. Click **Add Dialogue Line**.
   - Repeat Steps 3–5 for every new line you want to add to this conversation.
6. Check the **Validation** status pill (`Valid`), preview your new lines in the graph or **Media** tab, and click **`Apply to Package`**.
   - Legendary Explorer commits the updated `WwiseBank`, appends your audio to your mod's `.afc`, and creates the `VO_<TLK>_m_Play` and `VO_<TLK>_f_Play` `WwiseEvent` exports (with `IsLocalised = True` and proper LE2 `References` or LE3 `Relationships.Bank` + `Links` + `DurationSeconds`) and `WwiseStream` export(s) directly inside the conversation's existing audio sub-package (`<conv>_d.Audio` + `.Int` in LE3, `<conv>_S` in LE2).
7. Press **`Ctrl+S`** to save the `.pcc`.

Now skip straight to **[Part 2A: Wiring the Line via FaceFXAnimSet & Dialogue Editor](#2a-wiring-a-native-dialogue-line-facefxanimset--dialogue-editor)** — you do **not** even need to move any exports because they are already in the target conversation's audio package!

---

### Option 3: Using a Fresh Bank or Cloned Donor Conversation

Use this option when:
- You are building a **brand-new conversation from scratch**, or
- You want to pipe lines from a separate **resource conversation** into a target conversation using a **FOVO** (which requires a full `BioConversation` export holding the borrowed lines).

Choose one:
- **Fresh Bank**: Follow [Authoring New Audio (LE2 & LE3)](Authoring-New-Audio-LE2-LE3.md) to create a new `WwiseBank`, then use **Bank → Add Conversation Dialogue Line (M/F)…** inside your new bank to add each line with proper localized M/F event pairs.
- **Cloned Donor Conversation**: Follow [Renaming & Re-IDing a WwiseBank for Safe Reuse (LE2 & LE3)](Renaming-a-WwiseBank-for-Safe-Reuse.md#workflow-b-cloning-a-full-donor-conversation-bioconversation--wwisebank) to clone and fully re-ID a donor conversation, then either replace its existing lines (Option 1) or add more lines directly into it (Option 2).
  - If you reuse an existing node in a donor conversation, update its TLK StringRef in **Dialogue Editor** via **Experiments → Change Audio Node StringRef** (if the text displays *"No Data"*, open **Tools → Manage TLKs**, click **Auto find TLKs** → **Reload TLKs**, then **Tools → Force Refresh**).

---

## Part 2: Making Your New Line Play in a Conversation

You have two ways to trigger your new dialogue line inside a conversation:

- **Method 2A (Native Dialogue Line)**: Wire the line into the speaker's `FaceFXAnimSet` and reference its TLK on a dialogue node.
  - *Best for:* Normal dialogue nodes, ambient dialogue (FOVOs can be unreliable for ambient lines), FaceFX interpolation between nodes, and lines added directly into the target conversation's `WwiseBank` (Option 2).
- **Method 2B (FOVO / `SFXInterpTrackPlayFaceOnlyVO`)**: Pipe a line from a separate resource `BioConversation` into a target dialogue node.
  - *Best for:* Having a second character speak during a node, working around the rare LE3 "press space to advance" bug, or keeping compatibility patches isolated in a cloned resource conversation.

---

### 2A. Wiring a Native Dialogue Line (`FaceFXAnimSet` + Dialogue Editor)

#### Step 1: Ensure Exports Are Under the Target Conversation *(Skip if you used Option 2!)*

If your line was added directly into the target conversation's `WwiseBank` via Option 2, its `WwiseEvent` and `WwiseStream` exports are **already** in the target conversation's audio package — skip to Step 2.

If you created your line in a separate **resource bank/conversation** inside the same `.pcc`:
1. Open the `.pcc` in **Package Editor**.
2. Select both `WwiseEvent` exports (`VO_<TLK>_m_Play` and `VO_<TLK>_f_Play`) and change each export's **Parent Link** (in the **Metadata** tab) to the UIndex of the target conversation's audio package (`<target>_d.Audio` in LE3, or `<target>_S` in LE2).
3. Move the `WwiseStream` export(s) the same way — to `<target>_d.Audio.Int` in LE3, or `<target>_S` in LE2.

#### Step 2: Register the `WwiseEvent`s in the Speaker's Male & Female `FaceFXAnimSet`s

Every speaker in a conversation has a **Male** (`_M`) and **Female** (`_F`) `FaceFXAnimSet` (again corresponding to Shepard's gender). You must register the new line in **both**:

1. In **Package Editor**, locate the speaking character's **Male** `FaceFXAnimSet` export.
2. In the **Properties** tab, expand **`ReferencedSoundCues`**, click **`+`** to add a new array element, and enter the export UIndex of **`VO_<TLK>_m_Play`**. Note its new array index (e.g., index `14`).
3. Switch to the **FaceFX** tab on that same `FaceFXAnimSet`:
   - Right-click any existing line in the list and select **Clone** (the copy appears at the bottom).
   - Double-click the cloned line's **`Name`**, **`Path`**, and **`ID`** fields and replace the old TLK number with your new TLK number.
     - *Important:* Preserve exact vanilla formatting — keep leading zeros where the original field has them, and omit them where it does not.
   - Verify the line's **Sound Cue Index** matches the `ReferencedSoundCues` array index from Step 2.
   - *Lipsync / Duration note:* You can import generated lipsync here. If you are testing with placeholder FaceFX before generating lipsync, make sure at least one track/keyframe spans at least the full duration of your audio clip, otherwise the game may cut the line off early.
4. Repeat Steps 1–3 for the speaker's **Female** `FaceFXAnimSet`, referencing **`VO_<TLK>_f_Play`**.
5. Save the `.pcc` (`Ctrl+S`).

#### Step 3: Assign the TLK StringRef to the Dialogue Node

1. Open the target conversation in **Dialogue Editor**.
2. Select the dialogue node where your new line should play (or clone a node first — see [Cloning Dialogue Nodes Safely](#part-3-cloning-dialogue-nodes-safely) below) and set its **StringRef** to your new TLK ID.
3. Save (`Ctrl+S`). Your new line and FaceFX will now play natively in-game!

---

### 2B. Using a FOVO (`SFXInterpTrackPlayFaceOnlyVO`)

A **FOVO** (FaceOnlyVoiceOver) plays a line from any `BioConversation` loaded in the same `.pcc` (including a cloned resource conversation) during a dialogue node — even by a character who is not the node's primary speaker.

1. Open your target conversation in **Dialogue Editor** and note the export UIndex of your **resource conversation** (`*_dlg`) in the package's conversation list.
2. Select the target dialogue node, switch to the **Matinee** tab, and click to open **InterpEditor**.
3. In **InterpEditor**, right-click a group (the `Conversation` group is a good default) and select **Add New InterpTrack** → search for and add **`SFXInterpTrackPlayFaceOnlyVO`**.
4. In the new track's **Properties** panel, click **Add Property**:
   - Under `SFXGameActorInterpTrack`, add **`m_nmFindActor`**.
   - Under `InterpTrack`, add **`TrackTitle`**.
5. Add one element (`+`) to **`m_aTrackKeys`** and one element (`+`) to **`m_aFOVOKeys`**, then fill in the fields:
   - **`TrackTitle`**: A descriptive label for your own reference.
   - **`m_nmFindActor`**: The speaker's actor tag (`Player` for Shepard, `Owner` for the conversation owner, or the speaker's tag shown in Dialogue Editor's speaker dropdown).
   - **`m_aTrackKeys[0]`**: Set the start time in seconds (typically `0`).
   - **`m_aFOVOKeys[0]`**:
     - **`pConversation`**: Export UIndex of the resource `BioConversation` (`*_dlg`) holding the line.
     - **`nlineStringRef`**: TLK StringRef of the line to play.
     - **`bAllowInConversation`**: `True`
     - **`bSubtitleHasPriority`**: `True`
6. Close InterpEditor and silence the original vanilla line (if replacing rather than adding a second voice):
   - **LE3**: In Dialogue Editor's **Matinee** tab, check **`Non vocal line`**; in the **GUI Control** tab, check **`Hide subtitle`**. (You may also update the node's TLK StringRef for easier tracking.)
   - **LE2**: `Non vocal line` does not work reliably in LE2. Instead, open **InterpEditor**, select **`BioEvtSysTrackVOElements`** under the `Conversation` group, and move the vanilla VO keyframe to a timestamp *after* the total length of the node (e.g., past 3.0s on a 3-second node).
7. Reopen **InterpEditor**, select the main `InterpData`'s properties, add **`m_aBioPreloadData`**, add an entry, set **`pObject`** to the export UIndex of your new `SFXInterpTrackPlayFaceOnlyVO` track, and set **`fTime`** to the time the FOVO plays.
8. Save the package (`Ctrl+S`).

---

## Part 3: Cloning Dialogue Nodes Safely

When adding a **brand-new** branch or reply rather than replacing an existing node, right-clicking a node in **Dialogue Editor** and choosing **Clone Reply / Clone Entry** only duplicates the dialogue tree pointer — **both nodes still share the exact same `ExportID` and `InterpData`**. Any camera, animation, or audio edits made to one node will affect the other until you give the cloned node its own unique Interp sequence:

1. In **Dialogue Editor**, select the cloned node, switch to the **Matinee** tab, and click the **Sequence Editor** shortcut button.
2. Locate the node's four core sequence objects matching its current `ExportID` (`m_nNodeID`):
   - `ConvNode`
   - `Interp`
   - `EndCurrentConvNode`
   - `InterpData`
3. Right-click `ConvNode`, `Interp`, and `EndCurrentConvNode` and choose **Clone Object**.
4. Right-click `InterpData` and choose **`Clone Interpdata Tree`** *(important — a plain clone will not duplicate the cinematic tracks!)*.
5. Wire the input, output, and variable links on the cloned objects to match the original sequence.
6. Select the cloned `ConvNode` and change **`m_nNodeID`** to a unique number outside the vanilla range (e.g., prepend or append digits).
7. Close **Sequence Editor**. Back in **Dialogue Editor**, select your cloned node, switch to the **Matinee** tab, and double-click **`ExportID`** to update it to the new `m_nNodeID`.

> **Shortcut Tip:** Under **Experiments → Exkywor's Buttons for Lazy People → Clone node and sequence**, you can automatically clone a dialogue node along with its 4 core sequence objects and `Interp` variable links. Always inspect the resulting sequence in Sequence Editor afterward, as the shortcut does not copy extra output links or intermediate objects placed between `ConvNode` and `Interp`.
