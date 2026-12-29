# macOS

## Install

Download the disk image from the [releases](https://github.com/Berezhnyk/TauSharp/releases), open it and drag **TauSharp** to **Applications**:

- `tausharp-<version>-osx-arm64.dmg` for a Mac with an Apple chip
- `tausharp-<version>-osx-x64.dmg` for a Mac with an Intel processor

It needs macOS 14 or newer. The app is signed and Apple has checked it for malware, so macOS only asks once whether you want to open something from the internet.

- **Applications in your home folder** works too, if you may not change the one for all users.
- Later versions install [from the app](desktop.md#updates) or with `tau update`. The app is replaced as a whole, and only by one that the same developer has signed.
- To remove TauSharp, turn off **Use tau in Terminal** if you use it, and move the app to the bin. Your sessions, settings and sign-ins are in `.tausharp` in your home folder.

## `tau` in Terminal

Turn on **Settings > Appearance > Use tau in Terminal**. New terminal windows then know the commands `tau` and `tausharp`. This adds one line to the file that your shell reads at its start, such as `~/.zprofile`, and turning it off removes the line. It needs no administrator.

## Your shell's variables

The app asks your shell for its environment variables when it starts, so the agent finds programs from Homebrew, and API keys that you set in `~/.zshrc` work.

## Controlling other apps

The agent can control other apps with AppleScript, for example to add a note or read a calendar. macOS asks you the first time for each app. You can change your answer in **System Settings > Privacy & Security > Automation**. In a terminal, macOS asks for the terminal app instead of TauSharp.

## The archive

The releases also have `tausharp-<version>-osx-arm64.tar.gz` and `osx-x64.tar.gz`, a plain folder with the same programs. Folders from earlier versions go on updating themselves. To change to the app, install it and delete the folder: both use the same sessions, settings and sign-ins. The archive is not signed by a developer, so macOS may refuse to start it after a download with a browser.

## Limits

[Computer use](computer-use.md) does not work on macOS.

## Building the app

`eng/macos.sh` makes the app and the disk image from the archives of `eng/package.sh`, on a Mac with Xcode's command line tools. Without a certificate it makes a test version, which stays out of releases. `eng/macos-test.sh` installs, uses and updates it, and replaces the TauSharp in `/Applications`.

GitHub signs and notarizes the app for a release when the repository has these secrets:

| Secret | Value |
|---|---|
| `APPLE_CERTIFICATE` | A certificate of the kind Developer ID Application with its private key, as a `.p12` file in base64 |
| `APPLE_CERTIFICATE_PASSWORD` | The password of that file |
| `APPLE_KEY`, `APPLE_KEY_ID`, `APPLE_ISSUER_ID` | A key for App Store Connect, which also uploads the iPhone app |
