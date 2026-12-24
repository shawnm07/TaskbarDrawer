Fixes for 1.0.2, including one that could leave the drawer empty.

## Download

- **TaskbarDrawer-1.0.3.zip**: the drawer. Not sure? Take this one.
- **TaskbarDrawer-1.0.3-with-AppGroup.zip**: also installs [AppGroup](https://github.com/shawnm07/AppGroup/tree/notification-badges), a separate app that puts several apps behind one icon.
- **TaskbarDrawer.exe**: the drawer, without the zip.

Extract the zip and double-click **TaskbarDrawer**. Upgrading keeps your settings and icons.

## Fixed

- The drawer could turn up empty after everything was minimized.
- It could stay parted after a window preview had closed, or open that way with animation off.
- Names like 7-Zip lost their number. Now only two digits at the start are hidden, as in "01 Work".
- Groups with a comma in their name couldn't be hidden.
- Settings could go back to their defaults for a while if another program was using the settings file.
- The list of apps to add included manuals.
- Basic mode, for when the drawer keeps crashing, now leaves out everything it should.
- The installer now only runs Windows' own copies of the tools it uses.

## Unsigned, but you can check it

These files aren't code-signed, so Windows may say it protected your PC. Click **More info**, then **Run anyway**.

GitHub built them from the public source code and keeps a signed record of each one. [Check your download](https://github.com/shawnm07/TaskbarDrawer#check-your-download)

[Code signing policy](https://github.com/shawnm07/TaskbarDrawer#code-signing-policy) | [Privacy policy](https://github.com/shawnm07/TaskbarDrawer#privacy-policy) | [All changes](https://github.com/shawnm07/TaskbarDrawer/compare/v1.0.2...v1.0.3)
