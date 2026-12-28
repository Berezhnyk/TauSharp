# Google Play

What the Play Console asks for, apart from the app itself. The workflow **Android app**, started on `main` with a version, makes the `.aab` file, as `android-bundle` in its run. [The App Store](../app-store/README.md) has a list of its own.

| Field | Value |
|---|---|
| Name | TauSharp |
| Package name | `com.berezhnyk.tausharp`, which can never change |
| Default language | English (United States) |
| App or game, price | App, free |
| Category | Tools |
| Short description | Your coding agents work on your computer. See and answer them from your phone. |
| Full description | [description.txt](description.txt) |
| Website | https://github.com/Berezhnyk/TauSharp |
| Privacy policy | https://github.com/Berezhnyk/TauSharp/blob/main/docs/privacy.md |
| Ads | None |
| App access | Everything can be used without an account. Say how: tap **Try the demo without a computer** on the first page. More is in the [notes for Apple's review](../app-store/review-notes.txt). |
| Target audience | 18 and over. The app is a tool for developers and not for children. |
| Data safety | No data collected or shared. The app sends only to the user's own computer, over an encrypted connection, and nothing reaches the developer. |
| Content rating | No to violence, sexuality, gambling, purchases and to contact between users. If a question is about AI, say that an AI assistant writes the answers. |
| Government, financial and health features | None |

## Signature

Google Play signs what people install with a key that it keeps. The signature of the `.aab` file, made with `ANDROID_KEY`, only shows Google who uploads. With a key that Google made, the app from Google Play and the one from the GitHub releases can't update each other. For that, Google needs a copy of `ANDROID_KEY`, and takes it only before the first release in open testing or production.

## Pictures

Made from the demo, 1080 × 2160.

```sh
TAUSHARP_SHOTS=pictures dotnet run --project tests/TauSharp.Mobile.Tests --configuration Release -- -class TauSharp.Mobile.Tests.DemoTests
```

Upload `store-android-1` to `6`, in this order. `icon.png` (512 × 512) and `feature.png` (1024 × 500) are here.
