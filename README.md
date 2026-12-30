# TaskbarDrawer

A second row of apps above the Windows 11 taskbar. Keep the taskbar clean with only what you use all the time, and
hover its apps to slide up everything else, including [AppGroup](https://github.com/iandiv/AppGroup) groups.

![Hovering the taskbar slides the drawer up. It parts around window previews, opens groups' popups and shows notification counts](docs/drawer-recording.gif)

Hover to open, part around window previews, and open groups, with notification counts, at real speed.

![The drawer with TranslucentTB: the wallpaper shows through the drawer and the taskbar, even with a window behind them](docs/drawer-translucent.png)

With TranslucentTB, the wallpaper shows through the drawer and the taskbar, even with a window behind them.

![The drawer with the standard Windows taskbar and its own dark background](docs/drawer-default.png)

Without TranslucentTB, it has its own background, dark or light like Windows.

- **Leaves the taskbar alone:** nothing is patched, so a Windows update is unlikely to break it.
- **One small program:** double-click to install. It runs on the .NET Framework 4.8 that comes with Windows.
- **Any display setup:** per-monitor scaling, any resolution, multiple monitors with their own taskbars, taskbar
  on the top or bottom, left or center alignment, light or dark.
- **Light:** about 1% of one CPU core and 110 MB of memory on the machine it's developed on.
- **Your wallpaper through the drawer:** with TranslucentTB, live, even with apps in between, in its color and style.

## Install

In a terminal, with [winget](https://learn.microsoft.com/windows/package-manager/winget/):

```powershell
winget install shawnm07.TaskbarDrawer
```

That installs the drawer without AppGroup. Or download one of these from
[Releases](https://github.com/shawnm07/TaskbarDrawer/releases), extract it, and double-click **TaskbarDrawer** inside.

| | `TaskbarDrawer-x.y.z.zip` | `TaskbarDrawer-x.y.z-with-AppGroup.zip` |
|---|---|---|
| **Choose it if** | you want a second row of apps | you also want to put several apps behind one icon |
| **What you get** | The drawer | The drawer, plus [AppGroup](https://github.com/iandiv/AppGroup), with its icon already in the drawer |
| **Download** | 0.1 MB | 64 MB |
| **Runs in the background** | The drawer | The drawer and AppGroup |

**Not sure? Take the one without AppGroup.** You can add it later by running the other one, which keeps your settings
and icons.

<details>
<summary><b>More about AppGroup, and what happens if you already have it</b></summary>

A group is one icon that opens a little popup of apps: "Work", say, with Slack, Outlook and Excel in it. You make groups
in AppGroup, and they appear in the drawer on their own. It's a separate app that runs alongside the drawer, with its own
icon by the clock and its own entry in Windows Settings > Apps, so you can remove either one and keep the other. It's the
reason that download is so much bigger.

The one in the download is [this fork](https://github.com/shawnm07/AppGroup/tree/notification-badges), which adds
notification badges, sharper icons and popups that open exactly above the drawer.

If you already have AppGroup, the drawer shows your groups whichever you download:

- **Without AppGroup:** it uses the AppGroup you have.
- **With AppGroup:** yours is left alone if it's the same version or newer. If it's older, you're asked whether to update
  it. Your groups are kept either way. A portable AppGroup is always left alone.

</details>

It installs for your user only, to `%LOCALAPPDATA%\TaskbarDrawer`, and starts at sign-in. There's no administrator prompt,
unless you choose to update an AppGroup that was installed for everyone. The release isn't code-signed, so Windows may say
it protected your PC: click **More info**, then **Run anyway**. You can [check your download](#check-your-download) first,
or [build it yourself](#build).

The drawer opens once to show you where it is. After that, hover the apps on your taskbar and it slides up. Drag apps
onto it to add them, or click its first icon, TaskbarDrawer, and choose **Add app**.

**To upgrade** from any earlier version, run a newer one. Your settings and icons are kept.

**To uninstall**, go to Windows Settings > Apps > Installed apps. Your settings and icons are kept in
`%LOCALAPPDATA%\TaskbarDrawer` in case you come back; delete that folder to remove them too.

### Check your download

From 1.0.3 on, GitHub builds every download from public source code and keeps a
[signed record](https://github.com/shawnm07/TaskbarDrawer/attestations) of it. To check that yours is one of them and
hasn't been changed, use [GitHub's command-line tool](https://cli.github.com):

    gh attestation verify TaskbarDrawer.exe --repo shawnm07/TaskbarDrawer

It works on the zips too. Without that tool, compare what `Get-FileHash TaskbarDrawer.exe` says in PowerShell with the
SHA-256 beside the file under [Releases](https://github.com/shawnm07/TaskbarDrawer/releases).

This shows where the file came from, not what the program does; for that, the code is all here. From 1.0.4 on, you can also
[build it yourself](#build) from a release's source and get exactly the same `TaskbarDrawer.exe`.

Some antivirus programs flagged 1.0.2 and 1.0.3 as a generic threat, which we believe is a mistake. Few flag 1.0.4, which is
built with a newer compiler. If yours flags a download that passes this check, please
[open an issue](https://github.com/shawnm07/TaskbarDrawer/issues).

### Requirements

Windows 11 x64 or ARM64 with .NET Framework 4.8 (included). Windows 10 1809 or later can install it, but it isn't
tested there and the parts tied to the Windows 11 taskbar may not work. The taskbar has to be along the top or bottom of
the screen: with a vertical taskbar, the drawer stays closed. AppGroup's download is x64.

### Tested on

Windows 11 build 26300 with monitors at 200% and 175% scaling, the taskbar on the bottom, English Windows, Wallpaper
Engine, TranslucentTB and [this AppGroup fork](https://github.com/shawnm07/AppGroup/tree/notification-badges). Other
setups are designed for but not yet tested, so please [open an issue](https://github.com/shawnm07/TaskbarDrawer/issues)
if something's off. The app's own text is in English.

### Works well with

- **[AppGroup](https://github.com/iandiv/AppGroup):** groups of apps, [included if you want it](#install). Standard
  AppGroup works too: its popups open at the cursor and then move into place.
- **[TranslucentTB](https://github.com/TranslucentTB/TranslucentTB):** the drawer follows its color and style.

In this repository, `clean-taskbar.ps1` hides Search, Task View, Widgets and Copilot using Windows' own settings. It
restarts Explorer. `-Undo` restores them.

## What's in the drawer
1. Everything in `%LOCALAPPDATA%\TaskbarDrawer\Items` (shortcuts, files, folders), sorted by
   name. Start with two digits to order them: `01 Work.lnk` shows as "Work".
2. Every AppGroup group, found automatically in `%LOCALAPPDATA%\AppGroup\Groups`.
   New groups appear by themselves. Hide one in Settings > Apps & groups, or with `HideGroups=` in settings.

It's always at least three icons wide, with outlines where the next ones can go.

## Moving things between the bars (like the real taskbar)
- **Taskbar → drawer:** press an app on the taskbar and drag it up. The drawer slides up, the icon
  follows your cursor and an accent marker shows where it will land. Drop it and the app moves
  to the drawer and is unpinned from the taskbar (`UnpinOnMove=false` keeps it on both, in separate orders). Running apps that aren't pinned work too,
  including Store apps.
- **One of each:** an app or group can be on both bars, but only once in the drawer. Dropping
  something that's already there moves the existing icon to that spot and bounces it instead of
  adding a copy, and any duplicate shortcuts already in the Items folder stay hidden.
- **Drawer → taskbar:** drag a drawer icon onto the taskbar. Windows pins it, and once the pin
  shows up the drawer removes its copy.
- **Reorder:** drag icons within the drawer (other icons glide out of the way). The order is
  saved in `order.txt`.
- **Add from anywhere:** drop apps, files or folders from Start, Explorer or the desktop. Or pick from a list of your
  apps: Settings > Add app.

Right-click an icon for the same menu the taskbar shows: the app's jump list (pinned, recent and
its own tasks), the app itself, Unpin from drawer, and while it's running, Close window (plus End
task if that's on in Settings > System > For developers). Right-click the drawer's background for:
open drawer folder, show hidden groups, settings, reload, quit.

Apps inside a group's popup get the same menu, with Run as administrator, Open file location and
Edit this group in place of the Unpin line. Shift+right-click one for AppGroup's own menu.

## Notification pings
A red counter appears on the corner of a drawer icon when that app has an unseen notification.
Group icons add up their apps, and the Start button on the taskbar shows the total so you can see
it with the drawer closed. A ping clears when you open the app or dismiss the notification.
Counts come from the Windows notification store and from window titles like "(3) Inbox", the same
sources the AppGroup fork uses. Turn them off with `Badges=` and `StartBadge=` in settings.

## Wallpaper through the drawer

`WallpaperBackground` (Settings > General) shows the desktop background behind the icons, like a clear taskbar under
TranslucentTB, even with apps in between. Animated wallpapers such as Wallpaper Engine stay live. Desktop icons behind the
drawer show too.

A new install turns it on if you have TranslucentTB, and leaves it off if you don't. Color and style come from
TranslucentTB's `desktop_appearance` (and `battery_saver_appearance` in battery saver): `clear` and `opaque` match exactly,
`blur` and `acrylic` get only the color, and `normal` uses the drawer's own look. While TranslucentTB is closed, the
drawer goes back to its own background. If you don't have TranslucentTB you can still turn this on, with 55% black.

While the drawer is closed this costs nothing. If Wallpaper Engine pauses, the drawer's background pauses with it.

## Hidden icon and settings

TaskbarDrawer has an icon in the notification area (the ^ hidden icons, unless you drag it onto the
taskbar). Click it for Settings, Open drawer folder, Pause drawer, Restart and Quit.

Settings follows the Windows Settings layout, with a search box. General has what most people want; Appearance, Behavior,
Apps & groups, Notifications and Advanced have the rest. Changes apply as you make them and are saved
to `settings.ini`. Launching the exe again while it runs also opens Settings.

## If it stops

A small watchdog process keeps the drawer running. If the drawer crashes, is ended from Task Manager or stops
responding for 45 seconds, the watchdog starts it again, waiting a little longer each time if it keeps failing.
Quit from the menu or `--exit` stops both. If it stops three times in a row, most likely because a Windows update changed
something, it starts in a basic mode without previews, pings, jump lists and dragging from the taskbar, and says so in
Settings. Every start, stop and restart is written to `TaskbarDrawer.log` in
`%LOCALAPPDATA%\TaskbarDrawer`, with the reason.

## Behavior
- Clicking an app with several windows holds its previews open; the drawer stays parted around them
  until you pick one or dismiss them.
- Hover the apps on the taskbar, or within `AppsPadding` of them (not Start, the tray or the empty
  ends), for `HoverDelayMs` and the
  drawer slides up. Right-clicking an app opens its menu over the drawer, which stays until you
  choose something or move away; it leaves `HideDelayMs` after
  the cursor exits both. Clicking the taskbar (an app, Start…) dismisses it.
- Windows shows previews after 0.6 seconds on a new install rather than 0.4, so there's time to reach the drawer. It's
  Windows' own mouse hover time, so tooltips and menus in other apps may wait longer too. Change it with Settings >
  General > Window preview delay. Uninstalling puts back what you had.
- Move into the drawer while a preview is up and the preview stays, so nothing jumps. Windows closes its own, so the drawer
  shows live ones in the same place: click one to open that window. They don't have media buttons.
- It stays out of the way of Start, Search, Quick Settings, tray overflow, and window-preview
  thumbnails.
- When a taskbar app's window preview appears, the drawer parts around it. It waits until the preview
  is really on screen, so it never parts just because the cursor rested on an app.
- `settings.ini` changes apply live.

## Build

    powershell -ExecutionPolicy Bypass -File build.ps1     ->  bin\TaskbarDrawer.exe
    powershell -ExecutionPolicy Bypass -File install.ps1   builds and installs from source
    powershell -ExecutionPolicy Bypass -File package.ps1   ->  dist\, both downloads (-NoAppGroup for just the first)

No SDK is needed: the first build downloads Microsoft's C# compiler from nuget.org (23 MB) and checks it. It's always the same
version, so the same source always gives the same `TaskbarDrawer.exe`. The download with AppGroup also needs git and the
.NET 8 SDK or later, to build AppGroup from its own repository. Pushing a tag like `v1.0.0` publishes a
release through GitHub Actions, with the text in `docs\release-notes.md`, and submits it to winget, where Microsoft's
volunteers approve each version.

    TaskbarDrawer.exe --preview=8    show the drawer for 8 seconds without hovering
    TaskbarDrawer.exe --settings     open Settings
    TaskbarDrawer.exe --tray-menu    open the hidden icon's menu
    TaskbarDrawer.exe --exit         stop the running instance
    TaskbarDrawer.exe --no-watchdog  run without the watchdog, for debugging
    TaskbarDrawer.exe --basic --no-watchdog  run in basic mode
    TaskbarDrawer.exe --uninstall    uninstall (--quiet to not ask)

## Credits

Thanks to [AppGroup](https://github.com/iandiv/AppGroup) by IanDiv and
[TranslucentTB](https://github.com/TranslucentTB/TranslucentTB) by Charles Milette. See [CREDITS.md](CREDITS.md).

## License

MIT. See [LICENSE](LICENSE).

## Code signing policy

TaskbarDrawer is applying to the SignPath Foundation. If approved, free code signing will be provided by
[SignPath.io](https://signpath.io/), with certificates issued by the [SignPath Foundation](https://signpath.org/).
Releases so far are unsigned.

Author, reviewer and approver: [Shawn Marsee](https://github.com/shawnm07). Contributions from anyone else are reviewed
before they're merged, and each signing request will be approved by hand. See the [privacy policy](#privacy-policy).

## Privacy policy

TaskbarDrawer does not collect user data for the project or send telemetry, analytics, or crash reports.
It uses Windows information such as app names, window titles, jump lists, and notification counts locally
to display the drawer. It stores preferences, shortcuts, icon order, and diagnostic logs on your PC,
normally in `%LOCALAPPDATA%\TaskbarDrawer`. TaskbarDrawer has no automatic update checks.
When you open an external link from Settings or launch a shortcut from the drawer, Windows hands it
to your browser or the associated app.

The optional **with AppGroup** download includes a [separate AppGroup app](https://github.com/shawnm07/AppGroup/tree/notification-badges).
AppGroup keeps its settings, groups, and cached icons locally. By default it checks GitHub for updates
at startup. You can turn off **Check for updates on startup** in AppGroup's settings and still check manually.
AppGroup can also request remote icons from the hosts specified in internet shortcuts you add.
Those hosts may receive your IP address. GitHub's handling of requests is described in the
[GitHub General Privacy Statement](https://docs.github.com/en/site-policy/privacy-policies/github-general-privacy-statement).
