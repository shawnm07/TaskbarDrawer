# Credits

TaskbarDrawer itself contains no code from the projects below. It works alongside them and is not affiliated with or
endorsed by any of them. Each one belongs to its authors and is under its own license. The download with AppGroup includes
a build of the AppGroup fork, with its license, unchanged except for being packaged.

## Works with

- **[AppGroup](https://github.com/iandiv/AppGroup)** by IanDiv (MIT). Groups of apps on the taskbar. TaskbarDrawer
  finds its groups, shows them and opens them. How TaskbarDrawer counts notifications follows the sources
  AppGroup's fork uses.
- **[AppGroup fork](https://github.com/shawnm07/AppGroup/tree/notification-badges)** by shawnm07 (MIT), based on
  AppGroup. Adds notification badges, sharper group icons, popup placement and a popup that doesn't flash empty.
  This is the build TaskbarDrawer is tested with, and the one in the download with AppGroup. Standard AppGroup works too.
- **[TranslucentTB](https://github.com/TranslucentTB/TranslucentTB)** by Charles Milette and contributors (GPL-3.0).
  Makes the taskbar translucent. TaskbarDrawer only reads its `settings.json`, so the drawer's color and style match
  the taskbar.
- **[Wallpaper Engine](https://www.wallpaperengine.io/)** by Wallpaper Engine Team. Tested as the animated wallpaper
  that shows through the drawer. Any wallpaper works.

## Built on Windows

These are all part of Windows, so nothing extra is installed: .NET Framework 4.8 and WPF, UI Automation,
Desktop Window Manager live thumbnails, and `winsqlite3.dll` for reading the notification store. TaskbarDrawer also
uses some undocumented Windows shell interfaces for jump lists, which a Windows update could change. If one does, the
menus lose those sections and everything else keeps working.
