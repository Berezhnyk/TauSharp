# App Store

What App Store Connect asks for, apart from the app itself. `eng/testflight.sh` uploads the app, and a build in TestFlight can be chosen for the App Store.

| Field | Value |
|---|---|
| Name | TauSharp |
| Subtitle | Your coding agents at hand |
| Category | Developer Tools, second: Productivity |
| Promotional text | Your agents work on your computer. See what they do, answer their questions and start something new, from wherever you sit. |
| Keywords | `ai,agent,coding,code,developer,remote,assistant,programming,terminal,llm,git,open source` |
| Description | [description.txt](description.txt) |
| Support URL | https://github.com/Berezhnyk/TauSharp/blob/main/docs/phone.md#help |
| Marketing URL | https://github.com/Berezhnyk/TauSharp |
| Privacy policy URL | https://github.com/Berezhnyk/TauSharp/blob/main/docs/privacy.md |
| Copyright | 2026 Ivan Berezhnyk |
| Price | Free |
| App privacy | Data not collected. The app sends only to the user's own computer, and nothing reaches the developer. |
| Age rating | No to every kind of content, to web access, to ads, to purchases and to messages between users. Apple asks to count what an AI assistant may say, so check the wording of each question. |
| Content rights | No content of others |
| Sign-in for the review | Not required |
| Notes for the review | [review-notes.txt](review-notes.txt) |
| Mac and Apple Vision Pro | Off, because the app is not tested there |

## Pictures

Made from the demo, in the sizes for the 6.9-inch iPhone (1320 × 2868) and the 13-inch iPad (2064 × 2752). App Store Connect scales them for the others.

```sh
TAUSHARP_SHOTS=pictures dotnet run --project tests/TauSharp.Mobile.Tests --configuration Release -- -class TauSharp.Mobile.Tests.DemoTests
```

Upload `store-iphone-1` to `6` and `store-ipad-1` to `6`, in this order. The ones with an `x` are only for looking at.

The workflow `iphone.yml`, started with `pictures`, makes them and uploads them with [pictures.py](pictures.py) to the version in preparation. It replaces the ones that are there.
