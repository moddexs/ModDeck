# ModDeck

**Post a mod. Watch it go everywhere.**

ModDeck is a self-hosted, $0 mod-sharing platform: a Python standard-library server with SQLite and local file storage, a modern dark website, a real-time live feed, and a native Windows desktop app. Upload a mod, say which game it's for, and it appears on every connected screen instantly.

**Live showcase (GitHub Pages):** https://moddexs.github.io/ModDeck/  
**Run the live server on GitHub Codespaces:** https://codespaces.new/moddexs/ModDeck?quickstart=1  
**Repository:** https://github.com/moddexs/ModDeck  
**Download for Windows:** https://github.com/moddexs/ModDeck/releases/latest/download/ModdeckDesktop.exe

![ModDeck Desktop](docs/assets/shot-desktop.jpg)

## What it does

- **Upload with the game front and center.** Every upload must choose the game it belongs to, then attach a mod file (up to 300 MB by default). Names, versions, tags and descriptions round out the card.
- **Live everywhere, instantly.** New uploads, download counts and deletions stream over Server-Sent Events to every open browser tab and desktop app — no refresh needed. Reconnecting clients replay what they missed.
- **Accounts that just work.** Register or sign in with username or email. Passwords are hashed with PBKDF2-SHA256; sessions use HTTP-only cookies (and Bearer tokens for the desktop client).
- **Encrypted at rest.** Emails and uploaded mod files are encrypted with ChaCha20-Poly1305 using a 256-bit key that is kept outside the database. Passwords are one-way hashes and session tokens are stored only as hashes, so account data stays unreadable to anyone who sees the database or uploads folder. See [Encryption & privacy](#encryption--privacy).
- **Discover, search and filter.** Game chips, full-text search, sorting (Newest / Most downloaded / Name), "My uploads", and a detail view with a direct download link.
- **Native Windows companion.** `ModDeckDesktop.exe` is a single-file, self-contained WPF app (.NET 9) with custom dark chrome, the same live feed, upload progress, in-app downloads, delete-own-mod, and a settings panel where you can point it at **any** ModDeck server URL.
- **The server hosts the desktop download.** Drop the published exe into `downloads/ModdeckDesktop.exe` and the website's download panel picks up its size, SHA-256 and version automatically.

![ModDeck website](docs/assets/shot-web.jpg)

## Run the live server on GitHub (Codespaces)

GitHub Pages can only host static files, so the live uploads, accounts and real-time feed run in **GitHub Codespaces** — Codespaces — a real Linux machine on GitHub's cloud with an HTTPS URL, included free with GitHub accounts (personal accounts get free Codespaces hours every month).

1. Click **[Open ModDeck in GitHub Codespaces](https://codespaces.new/moddexs/ModDeck?quickstart=1)** and create the codespace.
2. The server starts automatically on port `8080` (`.devcontainer/start.sh`) and the browser opens the live site.
3. In the Codespaces terminal, add the sample library whenever you want:

   ```bash
   python3 tools/seed_demo.py --url http://127.0.0.1:8080
   ```

- **Sharing:** the forwarded port starts **private** — only your GitHub account can open it. To let other people use the site, open the **Ports** tab in Codespaces and set port `8080` to **Public** (the URL looks like `https://<codespace-name>-8080.app.github.dev`). Point the desktop app's server URL at the same address.
- **Data:** everything lives in `/workspaces/ModDeck/data` inside the codespace (SQLite database, encrypted uploads, `secret.key`). It is git-ignored, never pushed to GitHub, and survives stop/start — deleting the codespace deletes it.
- **Idle:** GitHub stops idle codespaces after about 30 minutes. Open the codespace (or its URL) again and the server starts back up. You can raise the idle timeout in your Codespaces settings.
- **Encryption key:** by default the key is generated at `data/secret.key`. For a setup where the database and key are never stored together, add a codespace secret named `MODDECK_SECRET_KEY` (Settings → Secrets → Codespaces) with a base64 32-byte key; the server uses it instead of writing `secret.key` to disk.

## Quick start (local)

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

Download `ModdeckDesktop.exe` from [Releases](https://github.com/moddexs/ModDeck/releases/latest) and run it — it is self-contained (win-x64), so no .NET runtime install is needed.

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

## Encryption & privacy

Account data and uploads are encrypted **at rest**, using only Python's standard library:

| Data | How it is protected |
| --- | --- |
| Passwords | Hashed with PBKDF2-HMAC-SHA256 (600,000 iterations, per-user salt). Never stored or recoverable. |
| Session tokens | Only a SHA-256 hash is stored in the database; the raw token exists only in the HTTP-only, SameSite cookie (or the desktop app's memory). |
| Emails | Encrypted with **ChaCha20-Poly1305** (RFC 8439) using a 256-bit key. A separate keyed HMAC-SHA256 digest lets you still sign in with your email; the plaintext is never written to SQLite. |
| Uploaded mod files | Encrypted on disk in authenticated 64 KB chunks with per-file keys (HMAC-SHA512 derived from the master key + a random per-file salt). Stored as `uploads/<id>.<ext>.enc`; downloads are decrypted on the fly and checked for tampering. |
| Existing data | Older databases with a plaintext `email` column are migrated automatically on startup, then vacuumed so the old plaintext is scrubbed. Old unencrypted uploads are still served. |

**Where the key lives**

- `MODDECK_SECRET_KEY` environment variable (or Codespaces secret) — takes priority, nothing key-related is written to disk. Accepts 32 bytes as base64/urlsafe-base64 or 64 hex characters.
- Otherwise a random key is generated on first start at `<data-dir>/secret.key` (owner-only permissions on Unix) — inside a Codespace that is under the git-ignored `data/` folder.

**What this means — and what stays public**

- The database, uploads folder and backups are useless to someone who gets a copy without the key. Even with the key, passwords and session tokens cannot be reversed.
- ModDeck is a sharing platform, so what other users see stays visible: creator username, mod name, game, description, tags, filename, size, SHA-256 and download count. The server must decrypt files in memory to send them to downloaders, and it does not scan uploads for malware.
- The codespace port starts **private** (only you). You choose when to make it public — until then nobody else can reach the site at all.
- The public GitHub repo and GitHub Pages showcase never contain the database, uploads, keys or accounts.
- Keep the key safe: if it is lost, encrypted emails can no longer be decrypted (you can still sign in with your username), and encrypted uploads cannot be recovered. Restoring the same `MODDECK_SECRET_KEY` or `secret.key` restores access.

## Going beyond localhost (still $0)

- **Same Wi-Fi / LAN:** `python server.py --host 0.0.0.0 --port 8080`, then visit `http://<your-computer-ip>:8080` from other devices. Point the desktop app's server URL to the same address.
- **Public internet:** run the server on any machine or VPS you already have and put it behind a reverse proxy or tunnel (e.g. Caddy, nginx, Cloudflare Tunnel). The server has no paid dependencies.
- **Important:** ModDeck stores uploads on local disk and serves them back without virus scanning. Only open a server to people you trust, and change the demo password if you used the seed script.

### GitHub Pages

`docs/` is a static showcase site for the project, published with GitHub Pages at https://moddexs.github.io/ModDeck/. GitHub Pages can only host static files, so it holds no accounts, uploads or live feed — it links to the source, the Codespaces launcher, setup steps and the desktop release download. The real server runs in GitHub Codespaces (see above). The repo must be public for Pages to be free.

## Project layout

```
server.py                     Python stdlib server: API, SSE, SQLite, encryption, static hosting
web/                          No-build website (HTML, CSS, JS, fonts, favicons)
desktop/ModdeckDesktop/       WPF app (.NET 9): XAML, code-behind, API client
.devcontainer/                GitHub Codespaces setup (auto-starts the server on port 8080)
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
