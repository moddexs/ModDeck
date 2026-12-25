# ModDeck

**Post a mod. Watch it go everywhere.**

ModDeck is a self-hosted, $0 mod-sharing platform: a Python standard-library server with SQLite and local file storage, a modern dark website, a real-time live feed, and a native Windows desktop app. Upload a mod, say which game it's for, and it appears on every connected screen instantly.

**Live showcase (GitHub Pages):** https://dylanhaase299-jpg.github.io/ModDeck/  
**Repository:** https://github.com/dylanhaase299-jpg/ModDeck  
**Download for Windows:** https://github.com/dylanhaase299-jpg/ModDeck/releases/latest/download/ModdeckDesktop.exe

![ModDeck Desktop](docs/assets/shot-desktop.jpg)

## What it does

- **Upload with the game front and center.** Every upload must choose the game it belongs to, then attach a mod file (up to 300 MB by default). Names, versions, tags and descriptions round out the card.
- **Live everywhere, instantly.** New uploads, download counts and deletions stream over Server-Sent Events to every open browser tab and desktop app — no refresh needed. Reconnecting clients replay what they missed.
- **Accounts that just work.** Register or sign in with username or email. Passwords are hashed with PBKDF2-SHA256; sessions use HTTP-only cookies (and Bearer tokens for the desktop client).
- **Discover, search and filter.** Game chips, full-text search, sorting (Newest / Most downloaded / Name), "My uploads", and a detail view with a direct download link.
- **Native Windows companion.** `ModDeckDesktop.exe` is a single-file, self-contained WPF app (.NET 9) with custom dark chrome, the same live feed, upload progress, in-app downloads, delete-own-mod, and a settings panel where you can point it at **any** ModDeck server URL.
- **The server hosts the desktop download.** Drop the published exe into `downloads/ModdeckDesktop.exe` and the website's download panel picks up its size, SHA-256 and version automatically.

![ModDeck website](docs/assets/shot-web.jpg)

## Quick start

Requires **Python 3.11+** (tested on 3.13). No pip installs, no Node, no database server.

```powershell
python server.py --open
```

Open http://127.0.0.1:8080. The first run creates `./data` (SQLite database + uploads). Use `python server.py --help` for options:

| Flag | Default | Purpose |
| --- | --- | --- |
| `--host` | `127.0.0.1` | Use `0.0.0.0` to accept connections from your LAN |
| `--port` | `8080` | HTTP port |
| `--data-dir` | `./data` | Where `moddeck.db` and uploads live |
| `--max-upload-mb` | `300` | Maximum mod file size |
| `--open` | off | Open the site in your default browser |

### Demo data (optional)

With the server running:

```powershell
python tools/seed_demo.py
```

This creates three creators and six sample mods. Demo password: `moddeck-demo` (`pixelmoss`, `novaforge`, `kitebyte`). Change these on any server that is reachable by other people.

## The desktop app

Download `ModdeckDesktop.exe` from [Releases](https://github.com/dylanhaase299-jpg/ModDeck/releases/latest) and run it — it is self-contained (win-x64), so no .NET runtime install is needed.

- First launch asks for a **server URL** (default `http://127.0.0.1:8080`), then lets you sign in or create an account.
- The server URL and "remember me" choice are saved to `%APPDATA%\Moddeck\settings.json`. Without "remember me", the session cookie is kept in memory only for that run.
- Downloads go to `%USERPROFILE%\Downloads\Moddeck`.
- Rebuild it yourself with the .NET 9 SDK:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\build-desktop.ps1
```

The script publishes a single-file Release build to `downloads\ModdeckDesktop.exe`, where `server.py` looks for it. To run the dev build instead:

```powershell
dotnet run --project desktop\ModdeckDesktop\ModdeckDesktop.csproj
```

## How the live feed works

- `GET /api/events` keeps an SSE connection open and sends `mod:new`, `mod:deleted`, `download` and `stats` events.
- Each event has an `id`; reconnecting clients send `Last-Event-ID` and receive missed events from a bounded replay buffer.
- Browsers use `EventSource`; the WPF app uses `HttpClient` with `ResponseHeadersRead` and reconnects automatically.
- Other API endpoints: `/api/auth/*`, `/api/mods`, `/api/mods/{id}`, `/api/mods/{id}/download`, `/api/mods/{id}/delete`, `/api/events`, `/api/app-info`, `/api/health`. See `server.py` for details; the API is small and documented inline.

## Going beyond localhost (still $0)

- **Same Wi-Fi / LAN:** `python server.py --host 0.0.0.0 --port 8080`, then visit `http://<your-computer-ip>:8080` from other devices. Point the desktop app's server URL to the same address.
- **Public internet:** run the server on any machine or VPS you already have and put it behind a reverse proxy or tunnel (e.g. Caddy, nginx, Cloudflare Tunnel). The server has no paid dependencies.
- **Important:** ModDeck stores uploads on local disk and serves them back without virus scanning. Only open a server to people you trust, and change the demo password if you used the seed script.

### GitHub Pages

`docs/` is a static showcase site for the project, published with GitHub Pages at https://dylanhaase299-jpg.github.io/ModDeck/. GitHub Pages can only host static files, so the live uploads, accounts and SSE feed run on your own ModDeck server — the Pages site links to the source, setup steps and the desktop release download. The repo must be public for Pages to be free.

## Project layout

```
server.py                     Python stdlib server: API, SSE, SQLite, static hosting
web/                          No-build website (HTML, CSS, JS, fonts, favicons)
desktop/ModdeckDesktop/       WPF app (.NET 9): XAML, code-behind, API client
downloads/                    Local drop for ModdeckDesktop.exe (git-ignored)
tools/seed_demo.py            Seeds demo creators and mods through the API
tools/make_icon.py            Generates the app icon and favicons
scripts/build-desktop.ps1     Publishes the single-file Windows exe
docs/                         Static GitHub Pages showcase site
```

## Notes & credits

- **Fonts:** Space Grotesk and Inter, bundled under the SIL Open Font License (`web/assets/fonts/OFL-*.txt`, `desktop/ModdeckDesktop/Assets/Fonts/OFL-*.txt`).
- **No paid services:** everything runs on Python's standard library, SQLite, local disk and .NET 9.
- ModDeck is a self-hosted project: upload only content you have the right to share.
