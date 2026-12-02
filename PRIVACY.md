# Privacy Policy

_Last updated: December 2, 2026_

FrontLine Lyrics displays song lyrics and translations in a desktop overlay. It can follow information from compatible media players or identify a song from system audio. This policy explains the information used for those features and the optional usage statistics and the Updates & Community bulletin board.

## Summary

- No account or login is required. The app does not ask for your name or email to use its features.
- Song recognition uses a short sample of system audio and an external recognition service. This is separate from usage statistics.
- Song information is sent to a lyrics service when looking up lyrics. Lyrics text is sent to a translation provider when you use translation.
- Updates & Community downloads a public, signed bulletin from GitHub Pages in supported Windows builds. It is read-only and does not require an account.
- Optional usage statistics describe app settings, openings of the Updates & Community screen, and basic technical context. They do not include your songs, lyrics, searches, or audio recordings.
- Communication between the desktop interface and its background engine stays on the same computer through localhost.

## Song Recognition, Lyrics, and Translation

### System audio and player information

In Listen mode, the app captures a short sample of the audio playing on your computer to identify the song. On Windows, this uses WASAPI loopback. The Linux version uses its platform-specific audio integration. Recognition uses Shazam through `shazamio`, sending audio-derived recognition data to the service to obtain a match.

The app does not keep audio recordings as a listening history. Capturing audio for recognition is separate from the optional statistics described below; audio recordings are not included in those reports.

When a compatible player provides track information, the app can use that information to follow playback. On Linux, this includes MPRIS. Track information can include the artist, title, playback state, and position needed to show and synchronize lyrics.

### Lyrics lookup and manual search

The artist and song title, whether obtained from recognition, a compatible player, or a manual search, are sent to **LRCLIB** to find lyrics. This information is needed for the lookup; it is not included in usage statistics.

### Translation

If you choose to translate lyrics, the lyrics text is sent to a translation provider. Depending on availability and the build, providers include Google Translate, MyMemory, or Bing, accessed through the app's translation libraries.

Turning off usage statistics does not disable the external requests needed for song recognition, lyrics lookup, or translation when you use those features.

## Optional Usage Statistics

The app can send configuration reports with limited aggregate feature-usage counts to **Aptabase** to help identify which settings and features are used.

The statistics option is enabled by default in the supplied Windows welcome screen and can be switched off there before continuing. You can also change it later in **Settings → General**. No settings report is sent before the welcome screen has been completed. Available controls and reported fields depend on the platform and build; the list below describes the expanded Windows report.

When enabled and configured, the report is sent as a `settings_snapshot` event, at most once every 24 hours after a successful send. It is a snapshot of settings, rather than a record of every click or setting change. If a request fails, the app may try again later.

### Settings included in the report

| Category | Information |
| --- | --- |
| Themes and background | Selected theme, active theme, automatic or manual theme mode, background opacity, and whether the theme appears behind lyrics |
| Lyric appearance | Font, font size, color, weight, style, bold and italic settings |
| Lyric layout | Number of lines or full-lyrics mode, and left, center, or right alignment |
| Language and translation | App language, translation language, and whether original lyrics are shown with a translation |
| Controls | Automatic mode, manual synchronization mode, overlay lock state, and the configured lock shortcut keys |
| Window | Width, height, position, and window state |
| Updates & Community | Whether the bulletin board is enabled (`updates_enabled`: `yes` or `no`), and the accumulated opening count (`updates_opened`), when the feature is available |
| Report details | Statistics setting and settings-schema version |

### Updates & Community opening count

Starting with Windows version 1.8.0, builds with Updates & Community available include a numeric `updates_opened` count in the periodic settings snapshot. Actual screen openings increment a local counter only while statistics are enabled and configured and the welcome screen has been completed. Automatic feed refreshes and rendering do not increment it. The counter persists across app restarts. No separate analytics request is made when the screen opens.

The count represents openings accumulated since the last successful report (or since statistics were enabled, if later). Failed sends retain the pending count for a later attempt. Openings during a successful send remain pending for the next report. Turning off statistics clears the pending count. The report also includes the `updates_enabled` preference; changing that preference does not send a separate event. These metrics do not establish a count of individual people.

### Technical details included with the event

Each event also includes a timestamp, app version, operating-system name, system language/locale, telemetry implementation version, and whether it is a debug build. Each settings report uses a newly generated session value. The sender does not create a permanent user identifier for these events.

### Information excluded from statistics

Settings reports do **not** include:

- Song titles, artists, lyrics, or translations.
- Search terms, playlists, or listening history.
- Audio recordings or song-recognition data.
- API keys or credentials.
- Your name, email address, or account details.

The configured shortcut is the combination of keys you selected in settings. It is not a recording of your keyboard activity.

### Recipient and controls

Reports go to [Aptabase](https://aptabase.com). As with other internet requests, the receiving service can see the connection's IP address. Its handling of requests and server-side data is governed by its own policies. The exclusions above describe the contents of the app's statistics events, not information automatically visible to a network service.

Disabling statistics prevents new settings reports from being initiated and clears the pending opening count. Requests already in progress may complete; disabling statistics does not undo reports already sent. The sender also requires an analytics key and endpoint to be configured; a build without that configuration does not send statistics. Building from source alone does not determine whether statistics are enabled or configured.

The implementation is available in the [project's source code](https://github.com/juliocax/FrontLine-Lyrics-Desktop), including `Telemetry.cs` and `MainWindow.TelemetrySettings.cs`.

## Updates & Community

Starting with version 1.8.0, the official Windows Microsoft Store edition includes a read-only bulletin board for project news and development updates. It is enabled by default and can be turned off in **Settings → General → Show updates & community button**. The feature is not enabled by default in ordinary source builds and is not included in the Linux version at this release.

When enabled, the app periodically requests a public [signed JSON feed](https://juliocax.github.io/FrontLine-Lyrics-Desktop/community/feed.signed.json) over HTTPS from GitHub Pages. Requests do not include an account, songs, lyrics, settings, or an app-generated user identifier. The feed client does not use cookies. GitHub may receive normal connection metadata, including your IP address, under its [privacy statement](https://docs.github.com/en/site-policy/privacy-policies/github-general-privacy-statement).

The app verifies both Ed25519 and ML-DSA-65 signatures before displaying bulletin content. It stores the verified feed, its version and verification state, and the last seen bulletin ID locally. These local records help display announcements and prevent acceptance of older or invalid content. The bulletin board does not support voting, comments, or submission of user content.

Turning off the bulletin board hides its button, stops scheduled feed checks and requests cancellation of any active feed download. It does not necessarily remove the local cache. Turning off usage statistics alone does not stop feed downloads while the bulletin board remains enabled. Conversely, turning off the bulletin board does not disable other optional statistics; its disabled preference can still be included in the settings report if statistics are enabled.

## Local Settings and Communication

The app saves preferences on your computer so they can be restored between sessions. These include appearance, lyric layout, languages, controls, window placement, the statistics preference, the pending bulletin opening count (when applicable), and the time of the last successful statistics report.

The desktop interface and Python background engine communicate through a local WebSocket connection bound to localhost. That connection does not send their messages to a remote server. The engine makes separate external requests for the features described above.

The app has no advertising-based tracking. Optional settings statistics are separate from its music-recognition and lyrics features.

## Third-Party Services

| Service | Information used or sent | Purpose |
| --- | --- | --- |
| Shazam, through `shazamio` | Recognition data derived from a short system-audio sample | Identify a song |
| [LRCLIB](https://lrclib.net/) | Artist and song title | Retrieve lyrics |
| Google Translate, MyMemory, or Bing | Lyrics text selected for translation | Translate lyrics |
| [Aptabase](https://aptabase.com) | Settings, aggregate bulletin opening counts, and technical details listed above | Optional usage statistics |
| [GitHub Pages](https://pages.github.com/) | Public bulletin feed request and ordinary connection metadata | Deliver Updates & Community announcements |

These services receive the requests needed for their features and may receive connection metadata such as an IP address. Their own policies govern how they handle information on their servers. This policy describes what FrontLine Lyrics does; it does not set retention periods or other practices for those services.

## Distribution and Platform Diagnostics

FrontLine Lyrics is distributed for Windows through the Microsoft Store and for Linux through the Snap Store and a `.deb` package in the GitHub repository.

Store, operating-system, and package-distribution services may handle download, update, crash, or diagnostic information under their own settings and privacy policies. These processes are separate from the app's optional usage statistics. Turning off those statistics does not change your operating system's or store's diagnostics settings.

For Microsoft services, see [Microsoft's Privacy Statement](https://privacy.microsoft.com/). For Linux installations, review the privacy and diagnostics settings of your distribution and the package service you use.

## Changes to This Policy

This document will be updated when the app's data handling changes. The date at the top identifies the latest revision.

## Contact

Questions can be raised through the [GitHub repository](https://github.com/juliocax/FrontLine-Lyrics-Desktop) or sent to **jcaxavier2@gmail.com**.
