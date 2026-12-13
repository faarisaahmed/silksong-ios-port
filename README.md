# Silksong iOS port

This turns your own PC copy of Hollow Knight: Silksong into an iPhone/iPad app (an IPA) that you sideload. It can also build BepInEx mods into the app.

There's no game in this repo. You need to own Silksong on Steam or GOG. The scripts rip your copy into a Unity project, apply the port, and build the IPA on your Mac.

Short version:

```
./setup "/path/to/Hollow Knight Silksong"    # once, takes a few hours
./build                                       # whenever you change mods, about 25 minutes
```

The rest of this file goes through everything step by step. If you've never done this kind of thing before, read it top to bottom once before starting.

### Common questions

**Do I need the PC version?** Yes. Everything is built from the Windows files of Silksong (Steam or GOG), even if you only want to play on iPhone. The Switch, PlayStation or Xbox versions can't be used.

**Can I add mods to an IPA someone else made?** Only to a mod loader IPA (`./build --mod-loader`, see [Mod loader IPA](#mod-loader-ipa)). Normal IPAs have the game's code compiled for iPhone with nothing for mod DLLs to hook into, so mods have to be built in on a Mac with `./build`.

**Can I drop mods into the Files app on my phone?** With a mod loader IPA, yes: put the mod's PC download in `BepInEx/plugins`, or use MODS on the title screen, then restart the game. With a normal IPA only mod settings (`.cfg`) and the files mods read (PNGs, sounds, text) can be changed on the phone, see [On the phone](#on-the-phone).

**What do I need for a modded IPA, in short?** A Mac with Xcode, the PC game files, and the mods' normal PC (BepInEx 5) downloads in `BepInEx/plugins/`. Then `./setup` once and `./build` each time you change mods.

**Do I need to rebuild for every mod change?** Yes, run `./build` again (about 25 minutes) and reinstall the IPA. Your saves stay.

---

## What you need

**A Mac.** This can't be done on Windows or Linux, because building an iPhone app needs Xcode and Xcode only runs on macOS. Apple Silicon (M1 or newer) is best. Intel Macs should work but are a lot slower and haven't been tested. You need a macOS version that runs Xcode 15 or newer (macOS 13.5 or later). With Xcode 15 the mod loader IPA compiles the game code for size instead of speed (`-Oz`), because Xcode 15 can't link game code over 128 MB and the mod loader's hook points take it past that; Xcode 16 or newer builds it at full speed.

**About 65 GB of free disk space** while setting up (75 to be comfortable). Roughly:

| What | Size |
|---|---|
| Xcode | 15-20 GB |
| Unity 6000.0.50f1 with iOS support | about 10 GB |
| The PC game files (setup deletes its copy once it no longer needs it) | about 8 GB |
| The ripped Unity project (plus Unity's cache) | about 40 GB |
| Build output and the IPA | 5-10 GB |

Once setup has finished you can get some back (see [Freeing up space](#freeing-up-space)). The project itself has to stay if you want to build with mods later. You can put the work folder on an external SSD with `--work` if your Mac is short on space. A slow USB hard drive will make everything take much longer.

**Silksong for PC (Windows version)**, on Steam or GOG. Even if you play on a Mac, the port is made from the Windows files. Getting them is covered below.

**An iPhone or iPad** with iOS 15 or newer, a cable, and an Apple ID to sign the app with (a free one works).

**Accounts:** a free Unity account (Unity needs a free Personal license to run), and your Steam or GOG account.

**Software** (all free):

- [Xcode](https://apps.apple.com/app/xcode/id497799835) from the Mac App Store
- [Unity Hub](https://unity.com/download), plus Unity **6000.0.50f1** with **iOS Build Support**. It has to be this exact version.
- [Sideloadly](https://sideloadly.io) to put the IPA on your phone
- Python 3 (comes with Xcode's command line tools)
- [Homebrew](https://brew.sh) and `innoextract`, only if you use the GOG installer

setup downloads the rest by itself: AssetRipper 2.0.0, the .NET 8 SDK (into `~/.dotnet`, no password needed), SteamCMD if you use Steam, UnityPy (to read the game's shaders) and a couple of small helper tools.

---

## Step 1: Install Xcode

1. Install Xcode from the App Store. It's big, so give it a while.
2. Open it once and let it install its extra components. Accept the license.
3. In Terminal, run `xcode-select --install` to get the command line tools (this is where `python3` comes from). If it says they're already installed, that's fine.

You don't need an Apple developer account for Xcode. setup builds the app unsigned, and Sideloadly signs it later.

## Step 2: Install Unity

1. Install Unity Hub and sign in with your Unity account.
2. Go to **Preferences > Licenses > Add** and pick **Get a free personal license**. Without this, Unity won't run in the background and setup will stop.
3. Go to **Installs > Install Editor > Archive > download archive**. Find **6000.0.50f1** on the Unity website and open it with Unity Hub.
4. When it asks for modules, tick **iOS Build Support**. You don't need anything else.

If you skip step 3, setup will offer to download and install 6000.0.50f1 for you. You still have to do steps 1 and 2 for the license.

## Step 3: Get the game files

Pick whichever matches where you own the game.

### GOG

1. Log in at gog.com and go to your library. Open Silksong.
2. Under the download options, switch the system to **Windows** and download the **offline backup installer**. That's a `setup_hollow_knight_silksong_....exe` file, possibly with some `.bin` files next to it. Keep them all in the same folder.
3. Install innoextract: `brew install innoextract`
4. You'll pass the `.exe` to setup in the next step. It unpacks it itself.

If you already have the Windows game folder from GOG Galaxy on a PC, you can copy that over instead. See "A game folder you already have" below.

### Steam

setup can download the Windows version with SteamCMD (Valve's command line Steam client):

```
./setup --steam your_steam_username
```

It asks for your Steam password and Steam Guard code in the terminal. Your login goes straight to Steam and isn't stored by these scripts.

You can also copy the folder from a Windows PC. On the PC, find it with Steam: right-click Silksong > Manage > Browse local files.

### A game folder you already have

Any Windows copy of the game folder works. It's the folder that has `Hollow Knight Silksong.exe` and `Hollow Knight Silksong_Data` in it. Copy it to the Mac (a USB stick or AirDrop is fine) and pass that folder to setup.

If that copy has mods installed (BepInEx), that's okay. setup removes BepInEx from its own copy before ripping and leaves your folder alone.

**Game version:** the port was made with GOG version 1.0.29315. Newer versions will usually work. If a game update changed one of the scripts the port edits, setup stops at "Patching the game scripts" and names the file.

## Step 4: Run setup

Download this repo (green **Code** button > **Download ZIP**, or `git clone`), open Terminal, and `cd` into it. Then run one of these:

```
./setup "/Users/you/Downloads/Hollow Knight Silksong"           # a game folder
./setup ~/Downloads/setup_hollow_knight_silksong_1.0.29315.exe  # GOG installer
./setup --steam your_steam_username                             # Steam
```

Tip: type `./setup ` with a space at the end, then drag the folder or .exe from Finder into the Terminal window to paste its path.

What it does, in order:

| Step | Time on an M1 |
|---|---|
| Checks Xcode, Unity, disk space; installs .NET if needed | a minute |
| Gets the game files | a few minutes (longer for Steam downloads) |
| Rips the game into a Unity project with AssetRipper | 15-30 min |
| Applies the port: iPhone code, touch controls, game script edits, asset layout, shaders | a few minutes |
| Opens the project in Unity for the first time | 20-40 min |
| Builds the iOS version (textures, asset bundles, Xcode project) | 45-90 min |
| Compiles the IPA with Xcode | 5-10 min |

So budget around 2-3 hours. Most of it is waiting, and you can use the Mac in the meantime, but it'll be slow. Plug in your charger and don't let the Mac go to sleep (`caffeinate -i ./setup ...` keeps it awake).

When it's done you get `output/Silksong.ipa`.

**If it stops partway:** read the red message, fix the problem, and run the exact same command again. Steps that already finished get skipped, so you won't redo the 30-minute ones. Logs are in `work/logs/`.

To start over from nothing, delete the `work` folder.

## Step 5: Install it on your phone

1. Open Sideloadly and plug in your iPhone. Trust the computer on the phone if it asks.
2. Drag `output/Silksong.ipa` into Sideloadly, enter your Apple ID, and press Start.
3. On the phone, go to **Settings > General > VPN & Device Management**, tap your Apple ID, and trust it.
4. On iOS 16 or newer, also turn on **Settings > Privacy & Security > Developer Mode** (the phone restarts).

With a free Apple ID the app stops opening after 7 days. Sideload it again with Sideloadly to refresh it. Your saves aren't touched. A paid Apple developer account makes it last a year.

### Moving your PC save over

Saves are `user1.dat` to `user4.dat` (one per slot). On PC they're usually in:

- Windows: `%USERPROFILE%\AppData\LocalLow\Team Cherry\Hollow Knight Silksong\<number>\`
- Mac: `~/Library/Application Support/unity.Team-Cherry.Silksong/<number>/`

Open the Files app on the phone (or Finder with the phone plugged in > Files tab), go to **On My iPhone > Silksong**, and copy the `.dat` files in while the game is closed. GOG saves are known to work. Steam saves use the same files and should too.

---

## Adding mods

Do setup first. After that, adding or changing mods means running `./build`, which takes about 25 minutes. It doesn't repeat the long setup steps.

1. **Download the PC version of the mod**, the normal BepInEx 5 one, from Thunderstore or Nexus. There's no special iOS version of any mod, so don't look for one.
2. **Check what it depends on.** On Thunderstore it's listed under "Dependencies". Download those too (but not BepInEx itself, that's already included). For example, QoL needs ModMenu and FsmUtil. If something's missing, build says so and leaves that mod out.
3. **Unzip each one into `BepInEx/plugins/`** in this repo, the same way you would on PC. Each mod usually gets its own folder with its DLLs and files.
   - If a mod comes with a `patchers` folder, those files go in `BepInEx/patchers/`.
   - If you want a mod to start with certain settings, put its `.cfg` file in `BepInEx/config/`.
4. **Close Unity** if you have the project open.
5. Run:
   ```
   ./build
   ```
6. Read the **Heads up** list at the end of "Reading mods". It tells you about anything in your mods that can't work on iPhone (more on that below). The rest of the mod still gets built in.
7. Install `output/Silksong-Modded.ipa` with Sideloadly like before. Installing over the unmodded version keeps your saves.

Other options:

```
./build --name MyMods          # writes output/MyMods.ipa
./build --sim                  # runs it in the iOS Simulator on your Mac instead, for testing
./build --bundle-id com.you.silksong-modded    # install it next to the unmodded app instead of replacing it
```

To remove a mod, delete its folder from `BepInEx/plugins` and run `./build` again.

A `BepInEx` folder from r2modman or Gale works as it is, including the libraries they put in `BepInEx/core` (MonoDetour). If a mod needs one of the common libraries in `modding/libraries.txt` (MonoDetour, UnityHelper, WavLib, FsmUtil, I18N, SilksongPrepatcher, AssetHelper, DataManager) and the folder doesn't have it, `./build` downloads it from Thunderstore and adds it.

### On the phone

In the Files app under **On My iPhone > Silksong**:

- `BepInEx/config/` has the mod settings. You can edit them there, and your changes stay when you install a new build.
- `BepInEx/plugins/` has the mods' files (skins, textures, text). It gets replaced every time you install a new build.
- `BepInEx/LogOutput.log` is the mod log, same as on PC. Look here first if a mod isn't working.
- `BepInEx/iosport/missing-hooks.txt` lists game functions a mod tried to patch that this build didn't expect. Copy it into this repo's `BepInEx/` folder and run `./build` again, and they'll be included.

### What mods can't do on iPhone

On PC, BepInEx loads mod DLLs while the game is running, and Harmony rewrites game functions in memory. iOS doesn't allow apps to load or change code at runtime, so `./build` does that work ahead of time and compiles everything into the app. Most mods work fine this way, but some things can't be done ahead of time:

- **Harmony transpilers and IL manipulators, and MonoDetour ILHooks** (they rewrite code). They're skipped, and the mod's other patches still work. MonoDetour Prefix and Postfix hooks (used by ModMenu and others) work like Harmony patches.
- **MonoMod hooks other than `Hook`** (`On.` / `IL.`, `ILHook`, `Detour`), `Reflection.Emit`, and loading DLLs at runtime. `new Hook(method, (orig, self, ...) => ...)` works, as long as the method has no `ref`/`out` parameters. A mod loader IPA also runs `ILHook`s (see below).
- **Asset bundles made for PC.** Unity bundles only work on the platform they were built for, so custom models and similar won't load. PNG, WAV and text files from mods are fine.
- **BepInEx 6 mods.** Only BepInEx 5 is supported.
- **Native DLLs** (C/C++).
- Patches on constructors and generic methods aren't supported yet.

If a mod mostly works but one feature doesn't, it's usually one of these.

### Mod loader IPA

```
./build --mod-loader          # writes output/Silksong-ModLoader.ipa
```

This builds an IPA with no mods in it that loads mods on the phone instead, so mods can be added without a Mac. It uses [HybridCLR](https://github.com/focus-creative-games/hybridclr) to run the mods' code, and every game method gets a hook point ahead of time so Harmony patches have something to attach to. It installs as its own app, **Silksong Mods** (bundle id `com.personal.silksong.mods`), next to the normal one. Use IMPORT SAVES in the settings panel to bring a save over.

The first run needs an internet connection to download HybridCLR and the libraries, and makes its own copy of the Unity project in `work-mods`. On a Mac's normal APFS disk that copy shares space with `work` until files in it change.

On the phone:

- **MODS** on the title screen lists the mods and whether each one loaded, turns them off and on, deletes them, and adds new ones: ADD MODS opens the Files picker, and takes a mod's `.dll` or its whole `.zip` from Thunderstore or Nexus. Mods load when the game starts, so quit (QUIT TO APPLY) and open it again after a change.
- Or copy mods into **Files > Silksong Mods > BepInEx > plugins** yourself, unzipped like on PC. Turned off mods go to `BepInEx/disabled`.
- The libraries in `modding/libraries.txt` (MonoDetour, UnityHelper, WavLib, FsmUtil, I18N, SilksongPrepatcher, AssetHelper, DataManager) are built in, like BepInEx and Harmony, so mods that need them work without adding them. SilksongPrepatcher has to be: it changes the game's code, which on iPhone can only happen when the IPA is built. Other dependencies have to be added like any mod; MODS shows what's missing ("needs org.silksong-modding.modmenu...").
- Optional dependencies don't have to be added. Architect, for example, works with SSMP (multiplayer) and QuickWarp when they're installed and without them when they aren't. The log notes them ("refers to SSMP, which isn't installed").
- **FN** (top right, next to MAP) opens a bar of F1 to F12 keys for mod menus. Tap FN or the bar's X to close it. In the layout editor (MENU + INV) the bar can be moved, and dragging its left or right edge makes it narrower or wider; the keys wrap onto more rows when it's narrow. FN can be deleted or added back like any button. Tapping the bar in the layout editor also opens its menu: **ADD KEYS** shows every key it can have (letters, numbers, Delete, Enter, arrows and so on), and a tapped key can be moved along the bar or removed.
- Taps work as mouse clicks, so mod windows with buttons and sliders can be used directly.
- **GET SKINS** in MODS downloads [Stitchwork](https://thunderstore.io/c/hollow-knight-silksong/p/SilksongSkinCreators/Stitchwork/) (the skin mod), version 0.9.1, the one the port's memory fixes for it are tested with. Once it's there the button is **ADD SKINS**: pick a skin's zip, as downloaded for PC. A newer Stitchwork added with ADD MODS loads too.
- MonoMod `ILHook`s work here, including ones on coroutines: the hook edits a copy of the method's original code (the build keeps it in the app), and the result runs as interpreted code. If a mod's IL pattern doesn't match the game, that hook is left out and logged, the same as on PC.
- A mod's embedded files (images and data packed into its DLL) load as on PC, and mods that load other DLLs from their folder with `Assembly.LoadFrom` (SSMP addons) get the copy that's already loaded.

On top of the limits above, mods loaded this way can't patch Unity engine functions (like `AudioSource.Play` or `SpriteRenderer.sprite`) or constructors. Patches like that show up in `LogOutput.log` as "has no hook point" and are skipped. Mods built in with `./build` don't have the engine function limit. Rarely, a mod passes the game a callback with an unusual mix of types that the build didn't prepare a bridge for; that shows up in the log as `NotSupportNative2Managed`. `modding/Unity/ModLoaderBridges.cs` lists the shapes that are covered, and adding the missing one there fixes it.

### Multiplayer

[SSMP](https://github.com/Extremelyd1/SSMP) works in the mod loader IPA. Add it with MODS > ADD MODS: pick `SSMP.zip` from [SSMP's releases](https://github.com/Extremelyd1/SSMP/releases/latest), then quit and reopen the game. Everyone playing needs the same SSMP version (and the same SSMP addons); PC players can join phones and the other way round.

- **Lobby code (easiest).** The host picks Start Multiplayer on the title screen, types a name, then Matchmaking > HOST LOBBY and a save. It shows a code like `8x92-AC44`. Everyone else types the code under Matchmaking and taps CONNECT. This goes through SSMP's lobby server, so it works over the internet without setting anything up. A few networks (some mobile data, strict school or work Wi-Fi) block the direct connection it makes; try another network if it won't connect.
- **Same Wi-Fi.** The host picks Direct IP, types `26960` as the port and taps HOST. The others type the host's IP address (Settings > Wi-Fi > the network > IP Address) and the same port, then CONNECT. iOS asks once for permission to use the local network.
- **Direct IP over the internet** needs UDP port 26960 forwarded on the host's router, or a VPN like Tailscale on everyone's devices.

The host's game is the server, so the others drop out when the host quits. Addons go in with ADD MODS, as a zip or a DLL. SSMP only looks for addons next to `SSMP.dll`, so ADD MODS puts them there (Files > Silksong Mods > BepInEx > plugins > SSMP). SSMP's chat needs a keyboard, so it can't be opened on the phone yet.

---

## Port features

- Touch controls with a joystick, d-pad or arrow keys (pick in the settings panel). They hide while you use a controller.
- Hold MENU + INV to edit the layout: drag buttons, resize them, change what they do or their shape, add and delete them, or move one back if it got dragged by accident. The HUD moves the same way, as one block or split into the masks, the spool and the rosary/shard counters.
- Controllers (Xbox, PlayStation, Switch, Backbone and other MFi ones) work. The left menu button (View, Share/Create, minus, Select) opens the inventory and the right one (Menu, Options, plus, Start) pauses. iOS doesn't report the PlayStation touchpad click, so Share does the inventory there.
- Rumble: on the controller when you're using one, otherwise the phone vibrates. The game's Controller Rumble setting turns it down or off.
- A settings panel (the gear on the title screen) for touch controls, screen width (full width or 16:9 like PC), render scale and other performance options.
- Automatic save backups in `SaveBackups/`, one file per save slot each time it changes (`Save 1 - 2026-11-04 19.30.dat`, the newest 15 kept), and an **Export saves** button that zips your saves to share or keep in iCloud.
- **Import saves** (title screen settings panel) takes a zip from Export saves, or `user1.dat` to `user4.dat` from a PC or another phone. `userN.dat` and a backup (`Save N - <date>.dat`) go into slot N, a `.dat` with any other name goes into the first empty slot. Whatever was in those slots is backed up to `SaveBackups/` first.
- **Export controls** and **Import controls** (settings panel) save the touch button layout as a JSON file and load it back, so a new copy of the app (or another phone) gets your layout without rearranging it. Any copy of the Silksong port takes it, including one built from another game version; the HK port's layout files aren't taken.
- Saves and mod files visible in the Files app.
- Builds with mods get an FN button with a bar of keys for mod menus (F1-F12 and ESC to start, more can be added), and mod loader IPAs a MODS screen on the title screen (see [Mod loader IPA](#mod-loader-ipa)).
- Runs at the screen's refresh rate instead of iOS's default 30 fps cap.

## Freeing up space

After setup has finished and the IPA works, you can delete:

- `work/tools/AssetRipper`, `work/tools/steamcmd`.
- `work/build/DerivedData` (about 6 GB). Xcode recreates it, the next build just takes a few minutes longer.
- The Unity installer leftovers in `work/tools`, if any.

Don't delete `work/ripped`. That's the project `./build` uses. `work-mods` is only for `./build --mod-loader`, and can be deleted if you don't make those; it's made again from `work` when needed. Its `build/XcodeSim-DerivedData` and `build/XcodeSim` can go any time.

## Getting port fixes

When this repo gets fixes, pull them and run setup again. It doesn't rip the game again, it just updates your Unity project and rebuilds the IPA (about an hour the first time after an update):

```
git pull
./setup
```

`./build` picks up fixes too, so if you only use modded builds you can just run that.

## Updating to a new game version

Get the new game files and run setup again with a fresh work folder:

```
mv work work-old
./setup "/path/to/new/game"
```

Delete `work-old` once the new one builds. Mods may need updating for a new game version too.

Setup uses the Unity version the game was made with (it reads it from `UnityPlayer.dll`), and offers to install it.

### A second app for a new game version

To keep the current app and its mods as they are and try a new version (Sea of Sorrow, 1.1.33339, made with Unity 6000.0.61f1) as its own mod loader app next to it:

```
./setup --work work-sos --project-only "/path/to/Hollow Knight Silksong 1.1"
./build --mod-loader --work work-sos --bundle-id com.personal.silksong.sos --app-name "Silksong SoS" --name Silksong-SeaOfSorrow
```

`--project-only` stops once the Unity project is made (the no-mods IPA isn't needed), and the first `./build` builds the game's assets for it (an hour or two, once). The app has its own name, saves and `BepInEx` folder. Bring saves over with Export saves and Import saves, and the button layout with Export controls and Import controls.

## Troubleshooting

**"Unity has no license"** - Open Unity Hub, sign in, and add a free Personal license under Preferences > Licenses.

**"build target was unsupported" (in assets.log or unity.log)** - The Unity license has expired: the free license works offline for about a month, then Unity still opens projects but turns off iPhone builds. Open Unity Hub and sign in, then build again.

**"these aren't the Windows game files"** - You gave it the Mac version of the game. Get the Windows version (see Step 3).

**"Patching the game scripts failed"** - Probably a game version the port doesn't know yet. The message says which file. Post it in an issue.

**AssetRipper "can't be opened because Apple cannot check it"** - setup clears that flag itself, but if macOS still blocks it, go to System Settings > Privacy & Security and click "Open Anyway", then run setup again.

**Sideloadly errors** - Usually the Apple ID. Free accounts can only have 3 sideloaded apps at a time. Remove an old one and try again.

**The app opens and closes straight away** - With a free Apple ID, it's been more than 7 days. Sideload it again.

**A mod doesn't work** - Check the Heads up list from `./build` and `BepInEx/LogOutput.log` on the phone. Make sure you have all of its dependencies.

**Running out of space during the build** - The Unity build needs room for its cache. Free up space or move the work folder to a bigger drive (`--work`), then run setup again.

## What's in this repo

| Path | What it is |
|---|---|
| `setup` | One-time setup: game files to Unity project to first IPA |
| `build` | Builds an IPA with the mods in `BepInEx/` |
| `port/` | The port itself: iPhone code, touch controls, editor build scripts, iOS plugins, art. Copied into the Unity project by setup. |
| `tools/patch_game.py` | The small edits made to the game's own scripts (online features off, controller fixes, rumble, save location, screen width) |
| `tools/update_project.sh` | Brings an already set up project up to date with fixes in this repo (setup and build both run it) |
| `tools/make_addressables_map.py` | Rebuilds the game's asset bundle layout for iOS from the PC game's catalog |
| `tools/decompile_shaders.py` | Rebuilds the game's shaders from the PC version's compiled Direct3D code |
| `tools/gen_shaders.py` | Replaces the empty shaders AssetRipper exports with the rebuilt ones (or approximations where it can't) |
| `tools/catdump`, `tools/bundledump` | Read the PC game's Addressables catalog and bundle contents |
| `tools/make_ipa.sh` | Compiles the Xcode project into an unsigned IPA |
| `modding/` | The mod tool: `Weaver` runs at build time (BepInEx patchers, Harmony hook points), `ModRuntime` runs on the phone (plugin loader, Harmony replacement, the mod loader's DLL loading), `Shared` is the iOS fixes made to mod DLLs, used by both |
| `scripts/sim.sh` | Runs a build in the iOS Simulator |
| `BepInEx/` | Put your mods here |

Everything setup and build make goes in `work/` (and `work-mods/` for the mod loader) and `output/`, which git ignores.

## Credits and notes

- Hollow Knight: Silksong is made by Team Cherry. Buy it. This repo doesn't contain the game, and IPAs built with it contain your copy of the game, so don't share them.
- [AssetRipper](https://github.com/AssetRipper/AssetRipper), [AddressablesTools](https://github.com/nesrak1/AddressablesTools) and [AssetsTools.NET](https://github.com/nesrak1/AssetsTools.NET) do the heavy lifting for reading the game.
- `modding/vendor/core` contains [BepInEx](https://github.com/BepInEx/BepInEx) 5.4.23.2 (LGPL-2.1), [HarmonyX](https://github.com/BepInEx/HarmonyX) (MIT), [Mono.Cecil](https://github.com/jbevain/cecil) (MIT) and [MonoMod](https://github.com/MonoMod/MonoMod) (MIT), unchanged.
- The libraries in `modding/libraries.txt` aren't in this repo; `./build` downloads them from Thunderstore: [MonoDetour](https://github.com/MonoDetour/MonoDetour) (MIT), [WavLib](https://github.com/SFGrenade/WavLib), [UnityHelper](https://github.com/silksong-modding/Silksong.UnityHelper), [FsmUtil](https://github.com/silksong-modding/Silksong.FsmUtil), [I18N](https://github.com/silksong-modding/Silksong.I18N), [SilksongPrepatcher](https://github.com/silksong-modding/Silksong.Prepatcher), [AssetHelper](https://github.com/silksong-modding/Silksong.AssetHelper) and [DataManager](https://github.com/silksong-modding/Silksong.DataManager) (EUPL-1.2; AssetHelper includes [AssetsTools.NET](https://github.com/nesrak1/AssetsTools.NET), MIT).
- The free version of AssetRipper doesn't export shaders. setup rebuilds almost all of them from the PC game's compiled shader code instead; a few (bloom, blur, the tracking trail and some lit shaders) are still approximations. Projects set up before this keep the approximations until setup is run again on the PC files.

Port by FaarisPorts.
