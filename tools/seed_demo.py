#!/usr/bin/env python3
"""Seed a local Moddeck server with example accounts and mods.

Usage:
    python tools/seed_demo.py --url http://127.0.0.1:8080

Every seeded account uses the password "moddeck-demo". Only use this for
local demos — never run it against a public server.
"""

from __future__ import annotations

import argparse
import http.cookiejar
import io
import json
import urllib.error
import urllib.parse
import urllib.request
import uuid
import zipfile

DEMO_PASSWORD = "moddeck-demo"

USERS = [
    ("pixelmoss", "pixelmoss@example.com"),
    ("novaforge", "novaforge@example.com"),
    ("kitebyte", "kitebyte@example.com"),
]

MODS = [
    {
        "user": "pixelmoss", "game": "Stardew Valley", "name": "Cozy Farm Overhaul", "version": "2.1.0",
        "summary": "Warmer farmhouse interiors, softer mornings, and 40 hand-painted crops that finally look like they belong together.",
        "description": "A full visual refresh for your farm.\n\n- 40 recolored crops and forageables\n- Hand-painted farmhouse and barn interiors\n- Optional softer lighting for rainy days\n- Works with most content patcher packs\n\nInstall: unzip into your Mods folder and launch the game.",
        "tags": "graphics, cozy, content-patcher", "ext": ".zip", "size": 18400, "offset_days": 5,
    },
    {
        "user": "novaforge", "game": "Minecraft", "name": "Lumen Shaders Lite", "version": "1.4.2",
        "summary": "Soft volumetric light and calm water without melting your GPU. Built for laptops and mid-range cards.",
        "description": "Lumen Shaders Lite keeps the moody golden-hour look while staying light on hardware. Includes three presets: Soft Morning, Overcast, and Lantern Night.",
        "tags": "shaders, performance, lighting", "ext": ".zip", "size": 2430000, "offset_days": 3,
    },
    {
        "user": "kitebyte", "game": "Cyberpunk 2077", "name": "Neon Rain Refused", "version": "1.0.3",
        "summary": "A grounded weather preset that trades constant downpours for slick streets, low fog, and rare heavy storms.",
        "description": "Tired of rain every night? This weather mod rebalances Night City's forecast with longer clear windows and dramatic storm build-ups.",
        "tags": "weather, immersion, graphics", "ext": ".zip", "size": 840000, "offset_days": 2,
    },
    {
        "user": "pixelmoss", "game": "The Elder Scrolls V: Skyrim", "name": "Quieter Dungeons", "version": "1.2.0",
        "summary": "Removes the constant ambient drum loop in ruins so you can hear draugr, traps, and your own footsteps.",
        "description": "A tiny audio mod with a big effect on tension. Draugr breathing, trap clicks, and wind through broken stone are untouched.",
        "tags": "audio, immersion, lore-friendly", "ext": ".7z", "size": 15200000, "offset_days": 1,
    },
    {
        "user": "novaforge", "game": "Terraria", "name": "Crafting QoL Plus", "version": "3.0.1",
        "summary": "Chain-crafting, favourite recipes, and a smarter material tracker that tells you what you can build right now.",
        "description": "Quality-of-life changes that stay out of the way. Press C to open the new crafting ledger; favourite any recipe to pin it to the side of your inventory.",
        "tags": "quality-of-life, ui, tmodloader", "ext": ".zip", "size": 640000, "offset_days": 0.4,
    },
    {
        "user": "kitebyte", "game": "Baldur's Gate 3", "name": "Better Inventory Sorting", "version": "0.9.4",
        "summary": "Sort party bags by weight, value, or act — and send camp supplies to the right chest with one click.",
        "description": "Adds sortable columns and a search bar to every container, plus a one-click 'send supplies to camp' button.",
        "tags": "ui, inventory, utility", "ext": ".zip", "size": 380000, "offset_days": 0.1,
    },
]


def make_zip(name: str, target_size: int) -> bytes:
    buffer = io.BytesIO()
    with zipfile.ZipFile(buffer, "w", zipfile.ZIP_DEFLATED) as archive:
        archive.writestr("README.txt", f"{name}\n\nThis is a harmless demo file created by Moddeck's seed script.\n")
        archive.writestr("manifest.json", json.dumps({"name": name, "demo": True}))
        if target_size > 200_000:
            archive.writestr("assets/padding.bin", uuid.uuid4().bytes * ((target_size // 16) + 1))
    return buffer.getvalue()


class LocalFriendlyCookiePolicy(http.cookiejar.DefaultCookiePolicy):
    """Lets Secure cookies work when seeding a Codespace through its local http://127.0.0.1 port."""

    def return_ok_secure(self, cookie, request):
        host = (urllib.parse.urlsplit(request.get_full_url()).hostname or "").lower()
        if cookie.secure and host in ("127.0.0.1", "localhost", "::1"):
            return True
        return super().return_ok_secure(cookie, request)


def request(opener, method, url, data=None, headers=None):
    req = urllib.request.Request(url, data=data, method=method, headers=headers or {})
    try:
        with opener.open(req, timeout=30) as resp:
            body = resp.read()
            return resp.status, json.loads(body.decode("utf-8")) if body else {}
    except urllib.error.HTTPError as error:
        body = error.read()
        try:
            parsed = json.loads(body.decode("utf-8"))
        except Exception:
            parsed = {"error": body.decode("utf-8", "replace")}
        parsed["_status"] = error.code
        return error.code, parsed


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--url", default="http://127.0.0.1:8080")
    args = parser.parse_args()
    base = args.url.rstrip("/")

    openers = {}
    for username, email in USERS:
        jar = http.cookiejar.CookieJar(policy=LocalFriendlyCookiePolicy())
        opener = urllib.request.build_opener(urllib.request.HTTPCookieProcessor(jar))
        status, payload = request(
            opener, "POST", f"{base}/api/auth/register",
            json.dumps({"username": username, "email": email, "password": DEMO_PASSWORD}).encode(),
            {"Content-Type": "application/json"},
        )
        if status == 409:
            status, payload = request(
                opener, "POST", f"{base}/api/auth/login",
                json.dumps({"identifier": username, "password": DEMO_PASSWORD}).encode(),
                {"Content-Type": "application/json"},
            )
        if status >= 400:
            print(f"Could not sign in {username}: {payload}")
            return 1
        openers[username] = opener
        print(f"Ready: {username}")

    created = 0
    for mod in MODS:
        opener = openers[mod["user"]]
        blob = make_zip(mod["name"], mod["size"])
        query = urllib.parse.urlencode({
            "name": mod["name"], "game": mod["game"], "version": mod["version"],
            "summary": mod["summary"], "description": mod["description"], "tags": mod["tags"],
            "filename": mod["name"].lower().replace(" ", "-").replace("'", "") + mod["ext"],
        })
        status, payload = request(opener, "POST", f"{base}/api/mods?{query}", blob, {"Content-Type": "application/octet-stream"})
        if status >= 400:
            print(f"Failed to upload {mod['name']}: {payload}")
            continue
        mod_id = payload["mod"]["id"]
        # Spread a few downloads across mods for a lived-in look.
        for _ in range((created * 3 + 2) % 7):
            try:
                with opener.open(f"{base}/api/mods/{mod_id}/download", timeout=15) as resp:
                    resp.read()
            except Exception:
                pass
        created += 1
        print(f"Uploaded: {mod['name']} ({mod['game']})")
    print(f"Done. Seeded {created} mods. Demo password: {DEMO_PASSWORD}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
