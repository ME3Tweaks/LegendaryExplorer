# LE2 & LE3: Authoring New Audio with the Wwise Bank Editor

This guide explains how to author brand-new audio — music, sound effects, UI stingers, or ambience — for **Mass Effect 2 (Legendary Edition)** and **Mass Effect 3 (Legendary Edition)** entirely inside Legendary Explorer's **Wwise Bank Editor**.

Unlike earlier workflows, you do **not** need the Wwise 2019 Authoring Tool, game-specific template projects, or any external encoder. Everything — WAV-to-Wwise Vorbis encoding, bus routing, volume and looping configuration, Play/Stop event creation, `.afc` writing, and Unreal Engine export synchronization — happens directly in Legendary Explorer, with no 200-clip limit and full support for **external AFC streaming**, **PCC-stored streaming**, and **embedded WEM** audio.

> **Supported Games:** Mass Effect 2 (LE) and Mass Effect 3 (LE).  
> This workflow does **not** apply to ME1 (which does not use Wwise) or Original Trilogy ME2/ME3 (which use older Wwise bank versions).

---

## Requirements

- **Legendary Explorer** (with the Wwise Bank Editor)
- Source audio files in **`.wav`** format (or pre-encoded LE `.wem` files)

---

## Concepts at a Glance

Before creating audio, it helps to know how the pieces fit together inside a `.pcc` package:

- **`WwiseBank`**: The Wwise SoundBank containing the object graph (`Event → Action → Sound / Container / MusicTrack`) that tells the Wwise engine what to play, how loud to play it, whether to loop, and which game **Audio Bus** (Music, SFX, Dialogue, UI, etc.) to route through.
- **`WwiseEvent`**: Unreal Engine export whose `Id` matches the FNV-1 hash of a Wwise `Event` inside the bank. Kismet, UI (`BioSFResources`), conversations, and weapons trigger audio through `WwiseEvent` exports.
- **`WwiseStream`**: Unreal Engine export representing a streamed audio file (stored in an external `.afc` file or directly inside the `.pcc`). Short SFX can alternatively be **embedded** directly inside the `WwiseBank` with no `WwiseStream` export needed.
- **Audio Bus**: Determines which in-game volume slider, pause behavior, and slowdown/time-dilation rules affect your sound. Always pick an appropriate game bus (for example, `NonSlowdown-Music` for music) instead of leaving it on the Master Bus, otherwise your audio will play at full volume regardless of game context or user settings.

---

## Walkthrough: Replacing the Title Screen Music (LE3)

In this walkthrough we will create a brand-new `WwiseBank`, import a looping `.wav` track with both **Play** and **Stop** events, and wire it into LE3's title screen. The exact same steps work for LE2 and for any other custom SFX or music in either game.

### 1. Open the Target Package in the Wwise Bank Editor

1. Open **Tools → Wwise Bank Editor** in Legendary Explorer.
2. Click **File → Open Package…** (or drag and drop a `.pcc` file onto the window) and open **`SFXGame.pcc`** (This is only for the title screen example. For your mod you will likely be adding audio to the level files that need it.).

### 2. Create a New `WwiseBank`

SoundBanks should group related audio cleanly rather than putting an entire mod's audio into a single bank.

1. In the menu bar, choose **Bank → New WwiseBank…** (or click the **New Bank** button in the toolbar).
2. Name your bank using a clear mod-specific name — for example, **`Wwise_MOD_TitleMusic`**.
   - Following BioWare's `Wwise_…` convention with a mod prefix makes it obvious the bank is custom and prevents name/ID collisions with vanilla banks.

### 3. Import Your WAV as a Sound Event

1. Click **`Import WAV → Event`** in the toolbar (or right-click empty space on the Node Graph canvas and select **Import WAV as New Sound Event…**).
2. Configure the **Import WAV as New Sound Event** dialog:
   - **Audio File (`.wav` / `.wem`)**: Click **Browse…** and select your `.wav` file.
   - **Sample Rate**: Choose the target sample rate (`48000 Hz` is recommended for music and high-quality SFX; `24000 Hz` is typical for dialogue).
   - **Storage**:
     - **`External AFC WwiseStream`** *(recommended for music & long audio)*: Encodes the audio into an `.afc` file alongside the `.pcc` and creates a `WwiseStream` export. Enter your mod's AFC name (without `.afc`), e.g. `Wwise_MOD_TitleMusic` or `SFX_MOD_MyMod`.
     - **`PCC-Stored WwiseStream`**: Stores the streamed WEM inside the `.pcc` itself (no external `.afc` needed; best for small standalone packages).
     - **`Embedded inside WwiseBank (DIDX/DATA)`**: Embeds the WEM directly in the bank binary (ideal for short UI/weapon SFX that need instant playback with zero streaming latency).
   - **Play Event Name**: Enter a descriptive name, e.g. **`Play_MOD_TitleMusic`**. The dialog displays the live FNV-1 hash ID automatically.
   - **Also create Stop Event**: Check this box! It automatically suggests **`Stop_MOD_TitleMusic`** (which you can customize). Creating a matching Stop event is good practice whenever your audio loops or needs to be stopped on screen transitions.
   - **Output Bus**: Select **`NonSlowdown-Music`** from the dropdown (for SFX, pick the appropriate SFX/UI/Ambient bus; the dropdown is pre-populated with LE2/LE3's known game buses from `Init.bnk`).
   - **Volume (dB)**: Set an initial volume offset. `0 dB` is often loud compared to vanilla Mass Effect audio — **`-6` to `-10 dB`** is a good starting range for music, and you can tweak it later at any time in the Inspector.
   - **Loop indefinitely**: Check this box so the track loops seamlessly when it finishes.
   - **Create / update UE WwiseEvent export(s)**: Keep this checked so Legendary Explorer creates the matching Unreal Engine `WwiseEvent` exports automatically when you apply the bank.
3. Click **Import**.

Legendary Explorer encodes your WAV to LE Wwise Vorbis and adds the full hierarchy (`Play` Event → `Play` Action → `Sound`, plus `Stop` Event → `Stop` Action → `Sound`) to the bank draft.

### 4. Inspect, Preview, and Validate

Before writing changes to the package, you can review and fine-tune everything safely in the draft:

- **Graph View**: You will see your `Play` and `Stop` Events wired to their Actions and `Sound` node, along with the resolved `NonSlowdown-Music` bus label.
  - Press **`L`** for Auto-Layout and **`F`** to frame the graph.
- **Inspector (Right Panel)**: Select the **`Sound`** node to adjust:
  - **Volume** (or any other property in the Properties list)
  - **Loop Indefinitely (`Loop = 0`)** checkbox
  - **Override Output Bus** dropdown
  - **Quick Event Buttons**: You can also add additional `+ Play Event` or `+ Stop Event` triggers for any Sound, Container, or Music node directly from the Inspector header or by right-clicking a node in the Graph.
- **Inline Audio Preview**: Click the **Play** button on the `Sound` node (or double-click the audio in the **Media** tab) to listen right inside the editor.
- **Validation Tab**: Verify the status pill in the toolbar reads **`Valid`** (0 errors).
- **Undo / Redo**: Every edit to the bank draft (including staged package export creation) supports full `Ctrl+Z` / `Ctrl+Y` undo until you apply.

### 5. Apply to Package and Save

1. Click **`Apply to Package`** in the toolbar (or **Bank → Apply Changes to Package**).
   - This validates and serializes the `WwiseBank`, creates the paired `WwiseEvent` (Play & Stop) and `WwiseStream` exports in the package, and writes/appends the encoded audio into your `.afc` file next to the `.pcc`.
   - The `WwiseEvent` exports will now appear directly in the Node Graph linked to your bank's Events.
2. Press **`Ctrl+S`** (or **File → Save Package**) to save `SFXGame.pcc`.

### 6. Wire the Events into the Game (`BioSFResources`)

For our Title Screen Music example, the game's UI audio table lives in `SFXGame.pcc`:

1. Click **Bank → Open Bank in Package Editor** (or open your saved `SFXGame.pcc` in **Package Editor**).
2. Find the **`BioSFResources`** export and locate entry **`103`** (the main menu / title screen audio entry).
3. Update its **Play** and **Stop** event object references to point to the UIndex of your new `Play_MOD_TitleMusic` and `Stop_MOD_TitleMusic` `WwiseEvent` exports.
4. Save `SFXGame.pcc` (`Ctrl+S`).

### 7. Ship the `.afc` File with Your Mod

If you used **External AFC WwiseStream** storage, Legendary Explorer created (or appended to) `<YourAfcName>.afc` in the same folder as your `.pcc`.

> **Important:** Make sure you copy `<YourAfcName>.afc` into your mod's `CookedPCConsole` folder alongside your modified `.pcc` file — otherwise the game will play silence when the event fires.

Launch the game and test! Advancing from the splash/title screen into the main menu verifies that both your **Play** and **Stop** events work properly.

---

## Going Further: Containers, Randomization, and Multi-Sound Banks

You are not limited to a single `Sound` per bank. Inside the Wwise Bank Editor you can build full Wwise hierarchies without leaving Legendary Explorer:

- **Add Hierarchy Objects**: Right-click empty canvas space (or use the **Add** menu) to create **Random/Sequence Containers**, **Switch Containers**, **Blend/Layer Containers**, **Actor-Mixers**, **Music Tracks**, **Music Segments**, **Attenuations**, and **States**.
- **Connect Nodes Visually**: Drag from a container's `Children` output pin to a `Sound`'s `Parent / Trigger` input pin, or from an `Action`'s `Target` pin to any container or sound.
- **Attach Events to Containers**: Select any Random/Sequence Container, Switch Container, Actor-Mixer, or Music Segment and click **`+ Play Event`** or **`+ Stop Event`** in the Inspector (or right-click the node in the Graph) to create a synced Play/Stop event for the whole container.
- **Replace Audio Anytime**: Select an embedded WEM or a `WwiseStream` in the **Media** tab and click **Replace** to swap in a new `.wav` file without touching any events or Kismet/UI references.
