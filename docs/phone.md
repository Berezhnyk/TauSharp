# Phone app

The TauSharp app for iPhone and Android shows what your agents do and lets you answer them from the sofa or on the way. The agents keep running on your computer, in the [desktop app](desktop.md). The phone talks to that computer directly, over your own Wi-Fi or over [Tailscale](https://tailscale.com), without a server of anyone in between.

## Install it on an iPhone

Get it from the [App Store](https://apps.apple.com/app/id6852453231). It needs iOS 16 or newer, and runs on an iPad too.

### Without the App Store

The App Store can be behind the newest release. Each [release](https://github.com/Berezhnyk/TauSharp/releases) also has the app as `tausharp-<version>-iphone.ipa`, which you sign with your own Apple account:

1. On Windows or a Mac, install [Sideloadly](https://sideloadly.io) and connect the iPhone with a cable. On Windows, Sideloadly also needs iTunes and iCloud from Apple's website, not from the Microsoft Store.
2. Drop the `.ipa` file into Sideloadly, enter your Apple account and press **Start**.
3. On the iPhone, trust your account under **Settings > General > VPN & Device Management**, and turn on **Settings > Privacy & Security > Developer Mode**.

With a free Apple account, the app works for 7 days and then has to be signed again. Sideloadly can do that by itself while the phone is in the same Wi-Fi. A paid Apple developer account makes it a year. The connection to your computer survives a new signature.

## Install it on an Android phone

The app needs Android 8 or newer and is not in Google Play.

1. On the phone, download `tausharp-<version>-android.apk` from the [release](https://github.com/Berezhnyk/TauSharp/releases) and open it.
2. Allow your browser to install apps when Android asks, and tap **Install**.

A newer version installs over the old one in the same way and keeps the connection to your computer. The app does not update itself.

## Try it without a computer

**Try the demo without a computer** on the first page opens a computer that exists only in the app, with made-up conversations. Everything can be tapped, no agent works there, and nothing leaves the phone. To leave, tap **Demo computer** and then **End the demo**.

## Connect

1. On the computer, open **Settings > Phone** and turn on **Let phones connect**. If the firewall asks, allow private networks.
2. Open the Camera app on the phone, point it at the code and tap the link. If the camera of an Android phone shows no link, use the QR code scanner in its quick settings.
3. Press **Connect**. The phone has to be in the same Wi-Fi as the computer, or both connected to Tailscale. **Cancel** stops it, and you can try again. When the phone asks whether TauSharp may find devices on your local network, allow it. Android asks that since version 17 and calls them nearby devices.

For use outside your home, install Tailscale on the computer and on the phone and sign in to the same account on both. A code that you show while Tailscale is on works at home and everywhere else. The phone also learns new addresses of the computer each time it connects.

The computer has to be on, and the desktop app has to be open or [in the tray](desktop.md#keep-running-in-the-tray). A computer that sleeps can't be reached.

## What it does

- Write as soon as the app opens. Your message starts a new conversation, or a session in the folder that you choose above the message box.
- Choose the model and its effort below the message box, for a new conversation or an open one. A new one starts with the defaults of the computer.
- See what needs you, what works and what is recent on the first page. **See all** lists every project, conversation and folder.
- Find what you completed under **Archived**, at the end of **See all**. Open one to read it. A new message moves it back to the others.
- Read projects, conversations and sessions while the agent works. The steps of an answer are one line, as on the computer; tap it for the list. With **Settings > Appearance > Noise-free conversations** turned off on the computer, tap a step to see its output or changes.
- Write messages and stop the agent. While it works, a message reaches it before its next step.
- Open the images, videos and documents of an answer. See [Files](#files).
- Answer questions. **Asks you** marks what waits for you.
- Read the threads of a project, answer them, and start, stop, continue or finish them.
- Hold a message to copy it. Swipe from the left edge to go back, or use the back gesture of Android.

Without a connection, what you opened stays readable, and what you write stays in the message box.

Not in the app: notifications while it is closed, sending pictures, settings and completing conversations. The choice of a model and its effort needs a TauSharp on the computer that is newer than 0.1.6. `/compact`, `/reload` and the commands of extensions work, others only on the computer.

## Files

The images, videos and documents that an answer brought are below it, as [on the computer](desktop.md#images-videos-and-documents). Images show themselves. Tap a file to load it from the computer and open it:

- On an iPhone, its own preview shows images, videos, audio, PDF, Word, Excel, PowerPoint, tables and web pages. Its share button saves a file, sends it, or opens it in another app. For a format that the iPhone does not know, such as WebM, the preview has only the name and that button.
- On Android, the app that you have for this kind of file opens it. Without one, Android offers to send the file to another app.
- Markdown, text and source code open in the app.
- A link in an answer opens the file that it leads to, also when that is source code. Pictures in your own messages open too.

A large file shows how far it is. Tap it again to stop, and once more to go on. If the connection ends, loading goes on when it is back. A file that is loaded opens without a connection too, until the app starts again: then the app deletes its copies. **Disconnect this phone** deletes them as well.

Files need a TauSharp on the computer that is newer than 0.1.9. With an older one, the app shows only their names.

## Safety

Whoever has a connected phone can use your agents, which can run commands on the computer.

- Nothing listens until you turn it on. The computer then waits on port 47611 and turns away every address outside private networks and Tailscale.
- The code works once and for 5 minutes. It also holds the fingerprint of the computer's certificate, so the phone notices if something else answers in its place. The connection is encrypted with TLS.
- The phone gets a file only when someone taps it. It can ask for files that the computer listed in a conversation, and for what a link leads to.
- Each phone gets its own key, which it keeps in the iPhone's keychain, or encrypted with a key in the Android Keystore. The computer keeps only a hash of it, in `phone.json` in the agent directory.
- **Remove** in **Settings > Phone** ends a phone's connection and its key at once. Do that when you lose a phone.

The [privacy policy](privacy.md) says what is kept where.

## Help

- **You need TauSharp on a computer first.** It is free, for Windows, macOS and Linux. Get it from the [releases](https://github.com/Berezhnyk/TauSharp/releases); the [quickstart](quickstart.md) goes on from there.
- **The phone does not find the computer.** The computer has to be on, with the desktop app open. Both have to be in the same Wi-Fi, or signed in to Tailscale. Guest networks often keep devices apart.
- **It worked before and now it does not.** On the iPhone, look under **Settings > Privacy & Security > Local Network** whether TauSharp is allowed. On Android 17 and newer, it needs the permission **Nearby devices**.
- **The code does not work.** It works once and for 5 minutes. Show a new one under **Settings > Phone** on the computer.

For anything else, [open an issue](https://github.com/Berezhnyk/TauSharp/issues). You get an answer there. Issues are public, so leave out anything private.

## Build it

The app is C# and [Avalonia](https://avaloniaui.net), like the desktop app. `src/TauSharp.Mobile` has its views, and its tests connect it to the real desktop app on any system. `src/TauSharp.Mobile.iOS` puts it on an iPhone and needs a Mac with Xcode and `dotnet workload install ios`. `eng/iphone.sh` builds the `.ipa` file, and `eng/iphone-test.sh` tries the app in a simulator.

`src/TauSharp.Mobile.Android` puts it on an Android phone. It needs the Android SDK, a JDK and `dotnet workload install android`, on any system. `eng/android.sh` builds the `.apk` file, and with a key also the `.aab` file for Google Play, and `eng/android-test.sh` tries the app in an emulator.

`eng/testflight.sh` signs the `.ipa` file and uploads it to TestFlight. On GitHub, each release does that when the repository has the variable `APPLE_TEAM_ID` and the secrets `APPLE_KEY_ID`, `APPLE_ISSUER_ID` and `APPLE_KEY`, which is the text of an App Store Connect API key with the role Admin. The workflow **iPhone app** does it without a release. [eng/app-store](../eng/app-store/README.md) has the text and the pictures for the App Store.

Android installs an update only when it is signed with the same key as the version before. A release has the Android app when the repository has the secret `ANDROID_KEY`, which is the text of a PEM file with a private key and its certificate. Make it once, and keep a copy: without it, everyone has to remove the app before they can install a newer one.

```sh
openssl req -x509 -newkey rsa:4096 -noenc -days 36500 -subj "/CN=TauSharp" -keyout android.key -out android.crt
cat android.key android.crt > android.pem
```

In Git Bash on Windows, write `//CN=TauSharp` instead of `/CN=TauSharp`.
