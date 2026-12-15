# Wwise Bank Editor Guides (LE2 & LE3)

The **Wwise Bank Editor** in Legendary Explorer provides full native editing of Mass Effect 2 (Legendary Edition) and Mass Effect 3 (Legendary Edition) Wwise SoundBanks (`WwiseBank`), including interactive node-graph authoring, WAV/WEM encoding, streaming `.afc` and embedded media management, validation, inline audio preview, and automatic synchronization of Unreal Engine `WwiseEvent` and `WwiseStream` exports.

No external Wwise Authoring Tool, template projects, third-party ID-changing utilities, or hex editing are required for any of the workflows below.

## Guides

1. **[Authoring New Audio (LE2 & LE3)](Authoring-New-Audio-LE2-LE3.md)**  
   Create a brand-new `WwiseBank`, import WAV/WEM audio with proper bus routing, volume, looping, and Play/Stop events, and wire it into the game (includes a complete Title Screen Music walkthrough).

2. **[Renaming & Re-IDing a WwiseBank for Safe Reuse (LE2 & LE3)](Renaming-a-WwiseBank-for-Safe-Reuse.md)**  
   Safely clone and fully re-ID any vanilla or donor `WwiseBank` (SFX, ambient, music, weapons, or conversation banks) together with its `WwiseEvent` and `WwiseStream` exports so it never collides with vanilla audio while preserving original buses, RTPCs, and dynamic FX filters.

3. **[Redirecting, Replacing, and Adding Audio to Conversations (LE2 & LE3)](Conversation-Audio-LE2-LE3.md)**  
   Replace existing dialogue lines, add brand-new NPC or Male/Female Shepard dialogue lines directly into an existing conversation's `WwiseBank` (inheriting `ActorMixer`, bus, and helmet/holocomm filters), or wire lines from a donor/resource bank using FaceFX or FOVOs.

## Supported Games & Compatibility

| Game | Wwise Bank Editor Support |
| --- | --- |
| **Mass Effect 2 (Legendary Edition)** | Full read/write support for LE2 v134 SoundBanks. *(Note: a small handful of unused legacy Original Trilogy v38 banks remain in vanilla LE2 packages and are shown as Read-Only because the LE2 engine cannot load them.)* |
| **Mass Effect 3 (Legendary Edition)** | Full read/write support for LE3 v134 SoundBanks. |
| **Mass Effect 1 (LE / OT)** | Not applicable (ME1 uses ISACT audio, not Wwise). |
| **Mass Effect 2 & 3 (Original Trilogy)** | Read-only / unsupported for bank authoring (older Wwise bank versions). |
