# ModDeck

**Post a mod. Watch it go everywhere.**

ModDeck is a self-hosted, $0 mod-sharing platform: a Python standard-library server with SQLite and local file storage, a modern dark website, a real-time live feed, and a native Windows desktop app. Upload a mod, say which game it's for, and it appears on every connected screen instantly.

**Live showcase (GitHub Pages):** https://moddexs.github.io/ModDeck/  
**Run the live server 24/7 for free (Fly.io):** https://github.com/moddexs/ModDeck#deploy-247-on-flyio  
**Run the live server on GitHub Codespaces (no card):** https://codespaces.new/moddexs/ModDeck?quickstart=1  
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

## Deploy 24/7 on Fly.io

GitHub Pages only serves static files, so the real server — accounts, uploads, live feed — needs a machine that stays on. **[Fly.io's Free plan](https://fly.io/docs/about/free-plan/)** (November 2026) includes **$5 of usage every month** once you add a credit card, which covers one small always-on Machine plus persistent storage — no sleeping, stable HTTPS URL, still $0 within the allowance.

The repo ships `Dockerfile`, `.dockerignore` and `fly.toml` tuned for that budget: one `shared-cpu-1x` Machine with 256 MB RAM, a 1 GB volume mounted at `/data`, health checks on `/api/health`, and auto-stop disabled.

### One-time deploy

From a clone of the repo (PowerShell):

```powershell
# 1. Install flyctl, then sign up (or: fly auth login)
powershell -ExecutionPolicy Bypass -Command "iwr https://fly.io/install.ps1 -useb | iex"
fly auth signup

# 2. Add a card to unlock the $5/month usage allowance (required for 24/7):
#    https://fly.io/dashboard/personal/billing

# 3. Create the app + volume and deploy. Pick a unique name when asked.
fly launch --copy-config --ha=false --name moddeck-yourname
```

- `--copy-config` reuses the checked-in `fly.toml`; `--ha=false` keeps it to a single Machine; `--name` lets you pick your subdomain (if it's taken, use another).
- On that first deploy Fly creates the `moddeck_data` volume (from `initial_size = "1gb"` in `fly.toml`) in the app's primary region (`iad`, Ashburn VA) and mounts it at `/data`. For another region edit `primary_region` in `fly.toml` before deploying; `iad` is one of the lowest-priced regions.
- Prefer clicking? [fly.io/dashboard/personal/new](https://fly.io/dashboard/personal/new) can launch from a GitHub repo, but check the plan it proposes against `fly.toml` (Machine size, `/data` volume mount, port 8080, env values) before confirming — the CLI command above applies the checked-in config exactly.

When it finishes, your library is live at **`https://<your-app-name>.fly.dev`** — the website, API and SSE feed share one HTTPS origin. Paste that URL into the desktop app's Server URL field (first-run screen or Settings).

### After the first deploy

```powershell
fly deploy                                        # push code changes (never touches /data)
fly apps open                                     # open https://<app>.fly.dev
fly logs                                          # live server logs
fly ssh console                                   # shell inside the Machine (data is in /data)
python tools/seed_demo.py --url https://<app>.fly.dev   # optional demo creators + mods
fly volumes list                                  # show the 1 GB moddeck_data volume
fly secrets set "MODDECK_SECRET_KEY=<base64 32 bytes>"  # optional: key off the volume
```

- **Encryption key:** by default the key is generated on first boot at `/data/secret.key` inside the volume (never in the image or repo). To supply the key from the start instead, create the app without deploying, stage the secret, then deploy:

  ```powershell
  fly launch --copy-config --ha=false --name moddeck-yourname --no-deploy
  fly secrets set --stage "MODDECK_SECRET_KEY=<base64 32 bytes>"
  fly deploy
  ```

  Changing the key *after* data exists makes old encrypted emails stop decrypting (see [Encryption & privacy](#encryption--privacy)); usernames/passwords still work.
- **HTTPS & cookies:** Fly terminates TLS and redirects HTTP to HTTPS. `MODDECK_SECURE_COOKIES=1` marks session cookies HTTPS-only, and `MODDECK_TRUST_PROXY=1` makes login rate limiting read the real client IP from Fly's proxy headers — without it every visitor looks like the proxy and a few bad passwords would lock everyone out for 5 minutes.
- **Live feed through the proxy:** the server sends an SSE heartbeat every 12 seconds, well inside Fly Proxy's idle timeout, so live updates keep flowing; file downloads stream straight through. Each open SSE connection counts against the service's request concurrency (soft limit 20 by default), which is plenty for a small community.
- **Uploads & disk:** mods up to 300 MB (`MODDECK_MAX_UPLOAD_MB`). The 1 GB volume holds the SQLite database plus encrypted uploads — raise `initial_size` (or `fly volumes extend`) before you outgrow it.
- **Scaling:** keep it at one Machine with volume auto-stop off. Fly volumes attach to one Machine at a time, so don't add `--ha` or a second Machine.

### Staying free (the $5/month math)

| Item | Rate | 30-day example |
| --- | --- | --- |
| `shared-cpu-1x` Machine, 256 MB RAM, always running | $2.19/month | $2.19 |
| 1 GB volume | $0.15/GB/month | $0.15 |
| Outbound transfer, US/EU (e.g. 10 GB/month) | $0.02/GB | $0.20 |
| **Example total** | | **$2.54** (about $2.66 left ≈ 130 GB more egress) |

- **A card is required for the $5/month allowance.** Without one, the Free plan gives only $1 of one-off credit and stops every Machine after 5 minutes of runtime — not usable for 24/7.
- **$5 is a cliff, not a soft cap.** If a month's usage goes over $5, Fly.io automatically moves the org to its Developer plan and bills that whole month's usage from the first cent at standard rates. Set a spend alert (Billing → spend alerts) and check usage now and then; heavy egress is the easiest way to cross $5.
- Inbound traffic and pulls from the Fly.io registry are free, so uploads and redeploys don't eat the budget. Staying under $5 means no charge.
- A 512 MB Machine ($3.69/month) or 1 GB Machine ($6.70/month) plus volume/egress would exceed the allowance — keep the 256 MB config in `fly.toml`.

## Run the live server on GitHub (Codespaces, no card)

No payment method? **GitHub Codespaces** runs the same server on GitHub's cloud — free with personal GitHub accounts, though idle codespaces sleep after about 30 minutes and don't have a fixed URL.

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

- `MODDECK_SECRET_KEY` environment variable or Fly.io secret (and Codespaces secret) — takes priority, nothing key-related is written to disk. Accepts 32 bytes as base64/urlsafe-base64 or 64 hex characters.
- Otherwise a random key is generated on first start at `<data-dir>/secret.key` (owner-only permissions on Unix) — on Fly.io that is inside the encrypted volume at `/data/secret.key`; locally/Codespaces it is under the git-ignored `data/` folder.

**What this means — and what stays public**

- The database, uploads folder and backups are useless to someone who gets a copy without the key. Even with the key, passwords and session tokens cannot be reversed.
- ModDeck is a sharing platform, so what other users see stays visible: creator username, mod name, game, description, tags, filename, size, SHA-256 and download count. The server must decrypt files in memory to send them to downloaders, and it does not scan uploads for malware.
- The public GitHub repo and GitHub Pages showcase never contain the database, uploads, keys or accounts.
- Fly.io and GitHub see the encrypted files and network traffic on their infrastructure — encryption at rest protects copies of the data without the key, and HTTPS protects it in transit; no hosting service can make a public website's own content invisible to the people you share the URL with.
- Keep the key safe: if it is lost, encrypted emails can no longer be decrypted (you can still sign in with your username), and encrypted uploads cannot be recovered. Restoring the same `MODDECK_SECRET_KEY` or `secret.key` restores access.

## Going beyond localhost (still $0)

- **24/7 on Fly.io:** the [Fly.io deploy guide](#deploy-247-on-flyio) above runs one always-on Machine with an encrypted persistent volume.
- **Same Wi-Fi / LAN:** `python server.py --host 0.0.0.0 --port 8080`, then visit `http://<your-computer-ip>:8080` from other devices. Point the desktop app's server URL to the same address.
- **Docker anywhere:** `docker build -t moddeck .` then `docker run -p 8080:8080 -v moddeck-data:/data moddeck`.
- **Public internet on your own machine:** run the server on any machine or VPS you already have and put it behind a reverse proxy or tunnel (e.g. Caddy, nginx, Cloudflare Tunnel) with `MODDECK_SECURE_COOKIES=1`.
- **Important:** ModDeck stores uploads on local disk and serves them back without virus scanning. Only open a server to people you trust, and change the demo password if you used the seed script.

### GitHub Pages

`docs/` is a static showcase site for the project, published with GitHub Pages at https://moddexs.github.io/ModDeck/. GitHub Pages can only host static files, so it holds no accounts, uploads or live feed — it links to Fly.io deploy steps, the Codespaces launcher, the source and the desktop release download. The real server runs on Fly.io (always on) or GitHub Codespaces (no card needed). The repo must be public for Pages to be free.

## Project layout

```
server.py                     Python stdlib server: API, SSE, SQLite, encryption, static hosting
web/                          No-build website (HTML, CSS, JS, fonts, favicons)
desktop/ModdeckDesktop/       WPF app (.NET 9): XAML, code-behind, API client
Dockerfile, .dockerignore     Container image for Fly.io / Docker (Python stdlib, unprivileged user)
fly.toml                      Fly.io app config: one always-on 256 MB Machine + 1 GB /data volume
.devcontainer/                GitHub Codespaces setup (no-card alternative; auto-starts server on 8080)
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
