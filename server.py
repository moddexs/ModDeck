#!/usr/bin/env python3
"""Moddeck - a zero-dependency mod sharing server and live website.

Everything here uses only the Python standard library:
  * HTTP server + JSON API + Server-Sent Events (live feed)
  * SQLite database (users, sessions, mods)
  * Local file storage for uploaded mods
  * Static hosting for the website and the desktop app download

Run it with:  python server.py
"""

from __future__ import annotations

import argparse
import base64
import hashlib
import hmac
import json
import mimetypes
import os
import posixpath
import queue
import re
import secrets
import shutil
import socket
import sqlite3
import struct
import sys
import threading
import time
import traceback
import urllib.parse
import webbrowser
from collections import deque
from contextlib import contextmanager
from datetime import datetime, timedelta, timezone
from email.utils import formatdate
from http import HTTPStatus
from http.cookies import SimpleCookie
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from typing import Any

APP_NAME = "Moddeck"
APP_VERSION = "1.0.0"
DESKTOP_FILENAME = "ModdeckDesktop.exe"

BASE_DIR = Path(__file__).resolve().parent
WEB_DIR = BASE_DIR / "web"
DOWNLOADS_DIR = BASE_DIR / "downloads"

PBKDF2_ITERATIONS = 240_000
SESSION_DAYS = 30
SESSION_COOKIE = "moddeck_session"
MAX_JSON_BYTES = 64 * 1024
MAX_UPLOAD_BYTES = int(os.environ.get("MODDECK_MAX_UPLOAD_MB", "300")) * 1024 * 1024
DEFAULT_MAX_UPLOAD_BYTES = MAX_UPLOAD_BYTES

USERNAME_RE = re.compile(r"^[A-Za-z0-9_]{3,20}$")
EMAIL_RE = re.compile(r"^[^@\s]{1,64}@[^@\s]+\.[^@\s]{2,}$")
VERSION_RE = re.compile(r"^[A-Za-z0-9._+\- ]{1,24}$")

MIME_TYPES = {
    ".html": "text/html; charset=utf-8",
    ".css": "text/css; charset=utf-8",
    ".js": "text/javascript; charset=utf-8",
    ".mjs": "text/javascript; charset=utf-8",
    ".json": "application/json; charset=utf-8",
    ".svg": "image/svg+xml",
    ".png": "image/png",
    ".jpg": "image/jpeg",
    ".jpeg": "image/jpeg",
    ".webp": "image/webp",
    ".gif": "image/gif",
    ".ico": "image/x-icon",
    ".woff2": "font/woff2",
    ".woff": "font/woff",
    ".ttf": "font/ttf",
    ".txt": "text/plain; charset=utf-8",
    ".md": "text/markdown; charset=utf-8",
    ".exe": "application/vnd.microsoft.portable-executable",
    ".zip": "application/zip",
}

CONTENT_SECURITY_POLICY = (
    "default-src 'self'; "
    "script-src 'self'; "
    "style-src 'self' 'unsafe-inline'; "
    "img-src 'self' data:; "
    "font-src 'self'; "
    "connect-src 'self'; "
    "object-src 'none'; "
    "base-uri 'self'; "
    "form-action 'self'; "
    "frame-ancestors 'none'"
)


# ---------------------------------------------------------------------------
# Small utilities
# ---------------------------------------------------------------------------


def now_iso(offset_days: int = 0) -> str:
    moment = datetime.now(timezone.utc) + timedelta(days=offset_days)
    return moment.isoformat(timespec="milliseconds").replace("+00:00", "Z")


def parse_iso(value: str) -> datetime:
    return datetime.fromisoformat(value.replace("Z", "+00:00"))


def b64e(raw: bytes) -> str:
    return base64.b64encode(raw).decode("ascii")


def sha256_hex(value: str) -> str:
    return hashlib.sha256(value.encode("utf-8")).hexdigest()


def hash_password(password: str) -> str:
    salt = secrets.token_bytes(16)
    digest = hashlib.pbkdf2_hmac("sha256", password.encode("utf-8"), salt, PBKDF2_ITERATIONS)
    return f"pbkdf2_sha256${PBKDF2_ITERATIONS}${b64e(salt)}${b64e(digest)}"


def verify_password(password: str, stored: str) -> bool:
    try:
        algo, iterations, salt_b64, digest_b64 = stored.split("$", 3)
        if algo != "pbkdf2_sha256":
            return False
        salt = base64.b64decode(salt_b64)
        expected = base64.b64decode(digest_b64)
        actual = hashlib.pbkdf2_hmac("sha256", password.encode("utf-8"), salt, int(iterations))
        return hmac.compare_digest(actual, expected)
    except Exception:
        return False


# ---------------------------------------------------------------------------
# Encryption at rest (ChaCha20-Poly1305 per RFC 8439, standard library only)
# ---------------------------------------------------------------------------
#
# Private account fields (emails) are encrypted with a 256-bit key that lives
# outside the database: either the MODDECK_SECRET_KEY environment variable /
# Codespaces secret, or <data-dir>/secret.key generated on first start.
# Passwords are never stored (PBKDF2-SHA256) and session tokens are only
# stored as SHA-256 hashes, so neither can be read even with the key.

SECRET_KEY_ENV = "MODDECK_SECRET_KEY"
SECRET_KEY_FILE = "secret.key"
ENC_PREFIX = "enc:v1:"
_EMAIL_AAD = b"moddeck:email:v1"

# Uploaded mod files are stored encrypted as: MAGIC (8) + random salt (16) + frames of [4-byte length][sealed chunk].
UPLOAD_MAGIC = b"MDECKENC"
UPLOAD_ENC_SUFFIX = ".enc"
FILE_SALT_BYTES = 16
FILE_CHUNK_BYTES = 64 * 1024
AEAD_TAG_BYTES = 16
MOD_FILE_AAD = b"moddeck:file:v1:"


def _rotl32(value: int, bits: int) -> int:
    return ((value << bits) & 0xFFFFFFFF) | (value >> (32 - bits))


def _chacha20_block(key: bytes, counter: int, nonce: bytes) -> bytes:
    state = [
        0x61707865, 0x3320646E, 0x79622D32, 0x6B206574,
        *struct.unpack("<8I", key),
        counter & 0xFFFFFFFF,
        *struct.unpack("<3I", nonce),
    ]
    working = state[:]

    def quarter_round(a: int, b: int, c: int, d: int) -> None:
        working[a] = (working[a] + working[b]) & 0xFFFFFFFF
        working[d] = _rotl32(working[d] ^ working[a], 16)
        working[c] = (working[c] + working[d]) & 0xFFFFFFFF
        working[b] = _rotl32(working[b] ^ working[c], 12)
        working[a] = (working[a] + working[b]) & 0xFFFFFFFF
        working[d] = _rotl32(working[d] ^ working[a], 8)
        working[c] = (working[c] + working[d]) & 0xFFFFFFFF
        working[b] = _rotl32(working[b] ^ working[c], 7)

    for _ in range(10):
        quarter_round(0, 4, 8, 12)
        quarter_round(1, 5, 9, 13)
        quarter_round(2, 6, 10, 14)
        quarter_round(3, 7, 11, 15)
        quarter_round(0, 5, 10, 15)
        quarter_round(1, 6, 11, 12)
        quarter_round(2, 7, 8, 13)
        quarter_round(3, 4, 9, 14)

    return struct.pack("<16I", *(((working[i] + state[i]) & 0xFFFFFFFF) for i in range(16)))


def _chacha20_xor(key: bytes, nonce: bytes, data: bytes, counter: int = 1) -> bytes:
    output = bytearray(len(data))
    for offset in range(0, len(data), 64):
        block = _chacha20_block(key, counter, nonce)
        counter += 1
        chunk = data[offset:offset + 64]
        for index, byte in enumerate(chunk):
            output[offset + index] = byte ^ block[index]
    return bytes(output)


def _poly1305(key: bytes, message: bytes) -> bytes:
    r = int.from_bytes(key[:16], "little") & 0x0FFFFFFC0FFFFFFC0FFFFFFC0FFFFFFF
    s = int.from_bytes(key[16:32], "little")
    modulus = (1 << 130) - 5
    accumulator = 0
    for offset in range(0, len(message), 16):
        chunk = message[offset:offset + 16]
        accumulator = ((accumulator + int.from_bytes(chunk + b"\x01", "little")) * r) % modulus
    return ((accumulator + s) & ((1 << 128) - 1)).to_bytes(16, "little")


def _pad16(data: bytes) -> bytes:
    return b"\x00" * ((16 - len(data) % 16) % 16)


def _aead_tag(otk: bytes, aad: bytes, ciphertext: bytes) -> bytes:
    mac_data = aad + _pad16(aad) + ciphertext + _pad16(ciphertext) + struct.pack("<QQ", len(aad), len(ciphertext))
    return _poly1305(otk, mac_data)


def aead_encrypt(key: bytes, nonce: bytes, plaintext: bytes, aad: bytes = b"") -> bytes:
    otk = _chacha20_block(key, 0, nonce)[:32]
    ciphertext = _chacha20_xor(key, nonce, plaintext)
    return ciphertext + _aead_tag(otk, aad, ciphertext)


def aead_decrypt(key: bytes, nonce: bytes, payload: bytes, aad: bytes = b"") -> bytes:
    if len(payload) < 16:
        raise ValueError("Encrypted value is too short")
    ciphertext, tag = payload[:-16], payload[-16:]
    otk = _chacha20_block(key, 0, nonce)[:32]
    if not hmac.compare_digest(tag, _aead_tag(otk, aad, ciphertext)):
        raise ValueError("Encrypted value failed authentication")
    return _chacha20_xor(key, nonce, ciphertext)


def decode_secret_key(text: str) -> bytes:
    """Accept a 32-byte key as base64 / urlsafe-base64 or as 64 hex characters."""
    cleaned = "".join(text.split())
    if len(cleaned) == 64:
        try:
            raw = bytes.fromhex(cleaned)
            if len(raw) == 32:
                return raw
        except ValueError:
            pass
    try:
        raw = base64.urlsafe_b64decode(cleaned + "=" * (-len(cleaned) % 4))
    except Exception as exc:
        raise ValueError("key is not valid base64 or hex") from exc
    if len(raw) != 32:
        raise ValueError("key must decode to exactly 32 bytes")
    return raw


def load_or_create_secret_key(data_dir: Path) -> bytes:
    """Load the encryption key from MODDECK_SECRET_KEY or <data-dir>/secret.key (created if missing)."""
    env_value = os.environ.get(SECRET_KEY_ENV, "").strip()
    if env_value:
        try:
            return decode_secret_key(env_value)
        except ValueError as exc:
            raise SystemExit(f"Cannot start ModDeck: {SECRET_KEY_ENV} is invalid ({exc}).")
    key_path = data_dir / SECRET_KEY_FILE
    if key_path.is_file():
        try:
            return decode_secret_key(key_path.read_text(encoding="utf-8"))
        except ValueError as exc:
            raise SystemExit(
                f"Cannot start ModDeck: {key_path} is not a valid key ({exc}). "
                "Restore the key or remove the file to generate a new one (existing emails become unreadable)."
            )
    raw = secrets.token_bytes(32)
    data_dir.mkdir(parents=True, exist_ok=True)
    fd = os.open(str(key_path), os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600)
    try:
        os.write(fd, base64.urlsafe_b64encode(raw) + b"\n")
    finally:
        os.close(fd)
    try:
        os.chmod(key_path, 0o600)
    except OSError:
        pass
    return raw


class SecretBox:
    """Encrypts private account fields at rest and derives a keyed lookup digest."""

    def __init__(self, key: bytes):
        self._key = key

    def encrypt(self, plaintext: str, aad: bytes = _EMAIL_AAD) -> str:
        if not plaintext:
            return ""
        nonce = secrets.token_bytes(12)
        sealed = aead_encrypt(self._key, nonce, plaintext.encode("utf-8"), aad)
        return ENC_PREFIX + b64e(nonce + sealed)

    def decrypt(self, token: str, aad: bytes = _EMAIL_AAD) -> str:
        """Decrypt a stored value; returns '' if it cannot be read (for example after a key change)."""
        if not token:
            return ""
        if not token.startswith(ENC_PREFIX):
            return token
        try:
            raw = base64.b64decode(token[len(ENC_PREFIX):])
            return aead_decrypt(self._key, raw[:12], raw[12:], aad).decode("utf-8")
        except Exception:
            return ""

    def lookup(self, value: str) -> str:
        """Deterministic keyed digest (HMAC-SHA256) so encrypted emails can still be matched on login."""
        return hmac.new(self._key, b"moddeck:email-lookup:v1:" + value.encode("utf-8"), hashlib.sha256).hexdigest()

    def _file_chunk_cipher(self, file_salt: bytes, index: int) -> tuple[bytes, bytes]:
        derived = hmac.new(
            self._key, MOD_FILE_AAD + file_salt + struct.pack(">Q", index), hashlib.sha512
        ).digest()
        return derived[:32], derived[32:44]

    def seal_file_chunk(self, chunk: bytes, file_salt: bytes, index: int) -> bytes:
        key, nonce = self._file_chunk_cipher(file_salt, index)
        aad = MOD_FILE_AAD + file_salt + struct.pack(">QI", index, len(chunk))
        return aead_encrypt(key, nonce, chunk, aad)

    def open_file_chunk(self, sealed: bytes, file_salt: bytes, index: int) -> bytes:
        key, nonce = self._file_chunk_cipher(file_salt, index)
        plain_len = len(sealed) - AEAD_TAG_BYTES
        if plain_len < 0:
            raise ValueError("Encrypted file chunk is too short")
        aad = MOD_FILE_AAD + file_salt + struct.pack(">QI", index, plain_len)
        return aead_decrypt(key, nonce, sealed, aad)


def clean_single_line(value: Any, max_len: int) -> str:
    if not isinstance(value, str):
        return ""
    text = re.sub(r"[\x00-\x1f\x7f]+", " ", value)
    text = re.sub(r"\s+", " ", text).strip()
    return text[:max_len]


def clean_multiline(value: Any, max_len: int) -> str:
    if not isinstance(value, str):
        return ""
    text = value.replace("\r\n", "\n").replace("\r", "\n")
    text = "".join(ch for ch in text if ch == "\n" or ch == "\t" or (ord(ch) >= 32 and ord(ch) != 127))
    text = re.sub(r"\n{3,}", "\n\n", text).strip()
    return text[:max_len]


def parse_tags(raw: Any) -> list[str]:
    if isinstance(raw, list):
        parts = [str(item) for item in raw]
    elif isinstance(raw, str):
        parts = re.split(r"[,\n]", raw)
    else:
        return []
    tags: list[str] = []
    seen: set[str] = set()
    for part in parts:
        tag = clean_single_line(part, 24).lstrip("#").strip()
        if not tag:
            continue
        tag = re.sub(r"[^A-Za-z0-9 _+.\-]", "", tag).strip()[:20]
        if not tag or tag.lower() in seen:
            continue
        seen.add(tag.lower())
        tags.append(tag)
        if len(tags) >= 5:
            break
    return tags


def clean_filename(raw: Any) -> str:
    if not isinstance(raw, str):
        return "mod.zip"
    name = raw.replace("\\", "/").split("/")[-1]
    name = re.sub(r"[\x00-\x1f\x7f\"<>:|?*]+", "", name).strip().strip(".")
    name = re.sub(r"\s+", " ", name)
    if not name:
        return "mod.zip"
    if len(name) > 110:
        stem, ext = os.path.splitext(name)
        name = stem[: 110 - len(ext)] + ext
    return name


def content_disposition(filename: str, disposition: str = "attachment") -> str:
    ascii_name = "".join(ch if 32 <= ord(ch) < 127 and ch not in '"\\' else "_" for ch in filename)
    if not ascii_name.strip("._"):
        ascii_name = "download.bin"
    return f"{disposition}; filename=\"{ascii_name}\"; filename*=UTF-8''{urllib.parse.quote(filename, safe='')}"


def format_size(num_bytes: int) -> str:
    size = float(num_bytes)
    for unit in ("B", "KB", "MB", "GB"):
        if size < 1024 or unit == "GB":
            if unit == "B":
                return f"{int(size)} {unit}"
            return f"{size:.1f} {unit}" if size < 100 else f"{size:.0f} {unit}"
        size /= 1024
    return f"{num_bytes} B"


# ---------------------------------------------------------------------------
# Database
# ---------------------------------------------------------------------------


class Database:
    def __init__(self, path: Path, box: SecretBox):
        self.path = Path(path)
        self.box = box
        self.path.parent.mkdir(parents=True, exist_ok=True)
        self.init_schema()

    @contextmanager
    def connect(self):
        conn = sqlite3.connect(str(self.path), timeout=20)
        conn.row_factory = sqlite3.Row
        try:
            conn.execute("PRAGMA foreign_keys = ON")
            conn.execute("PRAGMA busy_timeout = 20000")
            yield conn
            conn.commit()
        except Exception:
            conn.rollback()
            raise
        finally:
            conn.close()

    def init_schema(self) -> None:
        with self.connect() as conn:
            conn.execute("PRAGMA journal_mode = WAL")
            conn.executescript(
                """
                CREATE TABLE IF NOT EXISTS users (
                    id TEXT PRIMARY KEY,
                    username TEXT NOT NULL UNIQUE COLLATE NOCASE,
                    email_enc TEXT NOT NULL DEFAULT '',
                    email_lookup TEXT NOT NULL DEFAULT '',
                    password_hash TEXT NOT NULL,
                    created_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS sessions (
                    token_hash TEXT PRIMARY KEY,
                    user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
                    created_at TEXT NOT NULL,
                    expires_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS mods (
                    id TEXT PRIMARY KEY,
                    user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
                    name TEXT NOT NULL,
                    game TEXT NOT NULL,
                    version TEXT NOT NULL,
                    summary TEXT NOT NULL,
                    description TEXT NOT NULL DEFAULT '',
                    tags TEXT NOT NULL DEFAULT '[]',
                    filename TEXT NOT NULL,
                    stored_name TEXT NOT NULL,
                    size_bytes INTEGER NOT NULL,
                    sha256 TEXT NOT NULL,
                    downloads INTEGER NOT NULL DEFAULT 0,
                    created_at TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_mods_created ON mods(created_at DESC);
                CREATE INDEX IF NOT EXISTS idx_mods_game ON mods(game COLLATE NOCASE);
                CREATE INDEX IF NOT EXISTS idx_mods_user ON mods(user_id);
                CREATE INDEX IF NOT EXISTS idx_sessions_user ON sessions(user_id);
                """
            )
        self._migrate_legacy_users()
        with self.connect() as conn:
            conn.execute(
                "CREATE UNIQUE INDEX IF NOT EXISTS idx_users_email_lookup ON users(email_lookup) WHERE email_lookup <> ''"
            )

    def _migrate_legacy_users(self) -> None:
        """Upgrade databases created before encryption: plaintext email -> ciphertext + keyed lookup."""
        conn = sqlite3.connect(str(self.path), timeout=20, isolation_level=None)
        try:
            conn.execute("PRAGMA busy_timeout = 20000")
            conn.execute("PRAGMA foreign_keys = OFF")
            columns = [row[1] for row in conn.execute("PRAGMA table_info(users)").fetchall()]
            if not columns or "email" not in columns or "email_enc" in columns:
                return
            rows = conn.execute("SELECT id, username, email, password_hash, created_at FROM users").fetchall()
            conn.execute("PRAGMA secure_delete = ON")
            conn.execute("BEGIN IMMEDIATE")
            try:
                conn.execute("DROP TABLE IF EXISTS users_encrypted")
                conn.execute(
                    """
                    CREATE TABLE users_encrypted (
                        id TEXT PRIMARY KEY,
                        username TEXT NOT NULL UNIQUE COLLATE NOCASE,
                        email_enc TEXT NOT NULL DEFAULT '',
                        email_lookup TEXT NOT NULL DEFAULT '',
                        password_hash TEXT NOT NULL,
                        created_at TEXT NOT NULL
                    )
                    """
                )
                for user_id, username, email, password_hash, created_at in rows:
                    email_clean = (email or "").strip().lower()
                    conn.execute(
                        "INSERT INTO users_encrypted (id, username, email_enc, email_lookup, password_hash, created_at) VALUES (?, ?, ?, ?, ?, ?)",
                        (
                            user_id,
                            username,
                            self.box.encrypt(email_clean),
                            self.box.lookup(email_clean) if email_clean else "",
                            password_hash,
                            created_at,
                        ),
                    )
                conn.execute("DROP TABLE users")
                conn.execute("ALTER TABLE users_encrypted RENAME TO users")
                conn.execute(
                    "CREATE UNIQUE INDEX IF NOT EXISTS idx_users_email_lookup ON users(email_lookup) WHERE email_lookup <> ''"
                )
                conn.execute("COMMIT")
            except Exception:
                conn.execute("ROLLBACK")
                raise
            # Scrub the old plaintext out of freed pages and the write-ahead log.
            conn.execute("VACUUM")
            conn.execute("PRAGMA wal_checkpoint(TRUNCATE)")
        finally:
            conn.close()

    # -- users & sessions ---------------------------------------------------

    def create_user(self, username: str, email: str, password: str) -> dict[str, Any]:
        user_id = secrets.token_hex(12)
        created_at = now_iso()
        password_hash = hash_password(password)
        email_clean = email.strip().lower()
        with self.connect() as conn:
            conn.execute(
                "INSERT INTO users (id, username, email_enc, email_lookup, password_hash, created_at) VALUES (?, ?, ?, ?, ?, ?)",
                (
                    user_id,
                    username,
                    self.box.encrypt(email_clean),
                    self.box.lookup(email_clean),
                    password_hash,
                    created_at,
                ),
            )
        return {"id": user_id, "username": username, "email": email_clean, "createdAt": created_at}

    def find_user_for_login(self, identifier: str) -> sqlite3.Row | None:
        with self.connect() as conn:
            return conn.execute(
                "SELECT * FROM users WHERE username = ? COLLATE NOCASE OR email_lookup = ?",
                (identifier, self.box.lookup(identifier.strip().lower())),
            ).fetchone()

    def username_or_email_taken(self, username: str, email: str) -> str | None:
        with self.connect() as conn:
            row = conn.execute("SELECT 1 FROM users WHERE username = ? COLLATE NOCASE", (username,)).fetchone()
            if row:
                return "That username is already taken. Try another one."
            row = conn.execute("SELECT 1 FROM users WHERE email_lookup = ?", (self.box.lookup(email.strip().lower()),)).fetchone()
            if row:
                return "An account already exists for that email. Try signing in."
        return None

    def create_session(self, user_id: str) -> str:
        token = secrets.token_urlsafe(32)
        token_hash = sha256_hex(token)
        created = now_iso()
        expires = now_iso(SESSION_DAYS)
        with self.connect() as conn:
            conn.execute("DELETE FROM sessions WHERE expires_at <= ?", (now_iso(),))
            conn.execute(
                "INSERT INTO sessions (token_hash, user_id, created_at, expires_at) VALUES (?, ?, ?, ?)",
                (token_hash, user_id, created, expires),
            )
        return token

    def user_for_session(self, token: str) -> dict[str, Any] | None:
        if not token:
            return None
        token_hash = sha256_hex(token)
        with self.connect() as conn:
            row = conn.execute(
                """
                SELECT u.id, u.username, u.email_enc, u.created_at
                FROM sessions s JOIN users u ON u.id = s.user_id
                WHERE s.token_hash = ? AND s.expires_at > ?
                """,
                (token_hash, now_iso()),
            ).fetchone()
        if not row:
            return None
        return {
            "id": row["id"],
            "username": row["username"],
            "email": self.box.decrypt(row["email_enc"]),
            "createdAt": row["created_at"],
        }

    def delete_session(self, token: str) -> None:
        if not token:
            return
        with self.connect() as conn:
            conn.execute("DELETE FROM sessions WHERE token_hash = ?", (sha256_hex(token),))

    # -- mods ---------------------------------------------------------------

    def insert_mod(self, mod: dict[str, Any]) -> None:
        with self.connect() as conn:
            conn.execute(
                """
                INSERT INTO mods (id, user_id, name, game, version, summary, description, tags,
                                  filename, stored_name, size_bytes, sha256, downloads, created_at)
                VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, 0, ?)
                """,
                (
                    mod["id"], mod["user_id"], mod["name"], mod["game"], mod["version"], mod["summary"],
                    mod["description"], json.dumps(mod["tags"], ensure_ascii=False), mod["filename"],
                    mod["stored_name"], mod["sizeBytes"], mod["sha256"], mod["createdAt"],
                ),
            )

    def _base_mod_query(self) -> str:
        return """
            SELECT m.*, u.username AS author_username
            FROM mods m JOIN users u ON u.id = m.user_id
        """

    def get_mod(self, mod_id: str) -> dict[str, Any] | None:
        with self.connect() as conn:
            row = conn.execute(self._base_mod_query() + " WHERE m.id = ?", (mod_id,)).fetchone()
        return self.row_to_mod(row) if row else None

    def get_stored_name(self, mod_id: str) -> str | None:
        with self.connect() as conn:
            row = conn.execute("SELECT stored_name FROM mods WHERE id = ?", (mod_id,)).fetchone()
        return row["stored_name"] if row else None

    def list_mods(self, q: str = "", game: str = "", sort: str = "new", user_id: str | None = None) -> list[dict[str, Any]]:
        sql = self._base_mod_query() + " WHERE 1=1"
        params: list[Any] = []
        if user_id:
            sql += " AND m.user_id = ?"
            params.append(user_id)
        if game:
            sql += " AND m.game = ? COLLATE NOCASE"
            params.append(game)
        if q:
            escaped = q.replace("\\", "\\\\").replace("%", "\\%").replace("_", "\\_")
            needle = f"%{escaped}%"
            sql += (
                " AND (m.name LIKE ? ESCAPE '\\' OR m.game LIKE ? ESCAPE '\\' OR m.summary LIKE ? ESCAPE '\\'"
                " OR m.tags LIKE ? ESCAPE '\\' OR m.version LIKE ? ESCAPE '\\' OR u.username LIKE ? ESCAPE '\\')"
            )
            params.extend([needle] * 6)
        if sort == "downloads":
            sql += " ORDER BY m.downloads DESC, m.created_at DESC"
        else:
            sql += " ORDER BY m.created_at DESC"
        sql += " LIMIT 500"
        with self.connect() as conn:
            rows = conn.execute(sql, params).fetchall()
        mods = [self.row_to_mod(row) for row in rows]
        if sort == "trending":
            now = datetime.now(timezone.utc)
            def score(mod: dict[str, Any]) -> float:
                age_hours = max(0.0, (now - parse_iso(mod["createdAt"])).total_seconds() / 3600.0)
                return (mod["downloads"] + 1.0) / ((age_hours + 2.0) ** 0.45)
            mods.sort(key=score, reverse=True)
        return mods

    def game_counts(self) -> list[dict[str, Any]]:
        with self.connect() as conn:
            rows = conn.execute(
                """
                SELECT game AS name, COUNT(*) AS count, MAX(created_at) AS latest
                FROM mods GROUP BY game COLLATE NOCASE
                ORDER BY count DESC, latest DESC
                """
            ).fetchall()
        return [{"name": row["name"], "count": row["count"]} for row in rows]

    def stats(self) -> dict[str, int]:
        with self.connect() as conn:
            mods = conn.execute("SELECT COUNT(*) FROM mods").fetchone()[0]
            creators = conn.execute("SELECT COUNT(*) FROM users").fetchone()[0]
            downloads = conn.execute("SELECT COALESCE(SUM(downloads), 0) FROM mods").fetchone()[0]
            games = conn.execute("SELECT COUNT(DISTINCT game COLLATE NOCASE) FROM mods").fetchone()[0]
        return {"mods": mods, "creators": creators, "downloads": downloads, "games": games}

    def increment_download(self, mod_id: str) -> int | None:
        with self.connect() as conn:
            cur = conn.execute("UPDATE mods SET downloads = downloads + 1 WHERE id = ?", (mod_id,))
            if cur.rowcount == 0:
                return None
            return conn.execute("SELECT downloads FROM mods WHERE id = ?", (mod_id,)).fetchone()[0]

    def delete_mod(self, mod_id: str, user_id: str) -> bool:
        with self.connect() as conn:
            cur = conn.execute("DELETE FROM mods WHERE id = ? AND user_id = ?", (mod_id, user_id))
            return cur.rowcount > 0

    @staticmethod
    def row_to_mod(row: sqlite3.Row) -> dict[str, Any]:
        try:
            tags = json.loads(row["tags"]) if row["tags"] else []
        except Exception:
            tags = []
        return {
            "id": row["id"],
            "name": row["name"],
            "game": row["game"],
            "version": row["version"],
            "summary": row["summary"],
            "description": row["description"],
            "tags": tags,
            "filename": row["filename"],
            "sizeBytes": row["size_bytes"],
            "sha256": row["sha256"],
            "downloads": row["downloads"],
            "createdAt": row["created_at"],
            "author": {"id": row["user_id"], "username": row["author_username"]},
            "downloadUrl": f"/api/mods/{row['id']}/download",
        }


# ---------------------------------------------------------------------------
# Live event broker (Server-Sent Events)
# ---------------------------------------------------------------------------


class EventBroker:
    def __init__(self, history_size: int = 200):
        self._lock = threading.Lock()
        self._subscribers: set[queue.Queue] = set()
        self._history: deque[dict[str, Any]] = deque(maxlen=history_size)
        self._next_id = 1

    def publish(self, event_type: str, **payload: Any) -> dict[str, Any]:
        with self._lock:
            event = {"id": self._next_id, "data": {"type": event_type, **payload}}
            self._next_id += 1
            self._history.append(event)
            subscribers = list(self._subscribers)
        for subscriber in subscribers:
            self._offer(subscriber, event)
        return event

    @staticmethod
    def _offer(subscriber: queue.Queue, event: dict[str, Any]) -> None:
        try:
            subscriber.put_nowait(event)
        except queue.Full:
            try:
                subscriber.get_nowait()
            except queue.Empty:
                pass
            try:
                subscriber.put_nowait(event)
            except queue.Full:
                pass

    def subscribe(self, last_event_id: int | None) -> queue.Queue:
        subscriber: queue.Queue = queue.Queue(maxsize=300)
        with self._lock:
            self._subscribers.add(subscriber)
            if last_event_id is not None:
                for event in self._history:
                    if event["id"] > last_event_id:
                        self._offer(subscriber, event)
        return subscriber

    def unsubscribe(self, subscriber: queue.Queue) -> None:
        with self._lock:
            self._subscribers.discard(subscriber)

    def subscriber_count(self) -> int:
        with self._lock:
            return len(self._subscribers)


# ---------------------------------------------------------------------------
# Server context
# ---------------------------------------------------------------------------


class AppContext:
    def __init__(self, data_dir: Path, max_upload_bytes: int, web_dir: Path = WEB_DIR, downloads_dir: Path = DOWNLOADS_DIR):
        self.data_dir = Path(data_dir).resolve()
        self.uploads_dir = self.data_dir / "uploads"
        self.web_dir = Path(web_dir).resolve()
        self.downloads_dir = Path(downloads_dir).resolve()
        self.max_upload_bytes = max_upload_bytes
        self.uploads_dir.mkdir(parents=True, exist_ok=True)
        self.downloads_dir.mkdir(parents=True, exist_ok=True)
        self.box = SecretBox(load_or_create_secret_key(self.data_dir))
        self.db = Database(self.data_dir / "moddeck.db", self.box)
        self.broker = EventBroker()
        self.started_at = time.time()
        self._app_info_lock = threading.Lock()
        self._app_info_cache: tuple[tuple[int, int], dict[str, Any]] | None = None

    def app_info(self) -> dict[str, Any]:
        exe_path = self.downloads_dir / DESKTOP_FILENAME
        if not exe_path.is_file():
            return {"version": APP_VERSION, "filename": DESKTOP_FILENAME, "available": False, "sizeBytes": 0, "sha256": "", "maxUploadBytes": self.max_upload_bytes}
        stat = exe_path.stat()
        key = (stat.st_size, stat.st_mtime_ns)
        with self._app_info_lock:
            if self._app_info_cache and self._app_info_cache[0] == key:
                return dict(self._app_info_cache[1])
            digest = hashlib.sha256()
            with exe_path.open("rb") as handle:
                for chunk in iter(lambda: handle.read(1024 * 1024), b""):
                    digest.update(chunk)
            info = {
                "version": APP_VERSION,
                "filename": DESKTOP_FILENAME,
                "available": True,
                "sizeBytes": stat.st_size,
                "sha256": digest.hexdigest(),
                "maxUploadBytes": self.max_upload_bytes,
            }
            self._app_info_cache = (key, info)
            return dict(info)


# ---------------------------------------------------------------------------
# HTTP handler
# ---------------------------------------------------------------------------


class ModdeckHandler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    server_version = f"Moddeck/{APP_VERSION}"
    sys_version = ""
    ctx: AppContext  # injected by make_server

    # -- plumbing -----------------------------------------------------------

    def log_message(self, fmt: str, *args: Any) -> None:  # quieter logs
        if os.environ.get("MODDECK_VERBOSE"):
            sys.stderr.write("[%s] %s\n" % (self.log_date_time_string(), fmt % args))

    def _url(self) -> tuple[str, dict[str, list[str]]]:
        parsed = urllib.parse.urlsplit(self.path)
        raw_path = urllib.parse.unquote(parsed.path or "/")
        if len(raw_path) > 1:
            raw_path = raw_path.rstrip("/")
        return raw_path, urllib.parse.parse_qs(parsed.query, keep_blank_values=True)

    def _security_headers(self) -> None:
        self.send_header("X-Content-Type-Options", "nosniff")
        self.send_header("X-Frame-Options", "DENY")
        self.send_header("Referrer-Policy", "strict-origin-when-cross-origin")
        self.send_header("Permissions-Policy", "camera=(), microphone=(), geolocation=()")

    def _json(self, status: int, payload: Any, *, close: bool = False, extra_headers: dict[str, str] | None = None) -> None:
        body = json.dumps(payload, ensure_ascii=False, separators=(",", ":")).encode("utf-8")
        self._response_started = True
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self._security_headers()
        if extra_headers:
            for key, value in extra_headers.items():
                self.send_header(key, value)
        if close:
            self.close_connection = True
            self.send_header("Connection", "close")
        self.end_headers()
        if self.command != "HEAD":
            try:
                self.wfile.write(body)
            except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
                self.close_connection = True

    def _error(self, status: int, message: str, *, field: str | None = None, close: bool = False) -> None:
        payload: dict[str, Any] = {"error": message}
        if field:
            payload["field"] = field
        self._json(status, payload, close=close)

    def _read_json(self) -> dict[str, Any] | None:
        length_header = self.headers.get("Content-Length")
        if length_header is None:
            self._error(411, "Content-Length header is required", close=True)
            return None
        try:
            length = int(length_header)
        except ValueError:
            self._error(400, "Invalid Content-Length header", close=True)
            return None
        if length < 0 or length > MAX_JSON_BYTES:
            self._error(413, "Request body is too large", close=True)
            return None
        raw = self.rfile.read(length) if length else b""
        if not raw:
            self._error(400, "Request body is required", field="body")
            return None
        try:
            data = json.loads(raw.decode("utf-8"))
        except (UnicodeDecodeError, json.JSONDecodeError):
            self._error(400, "Invalid JSON body")
            return None
        if not isinstance(data, dict):
            self._error(400, "JSON body must be an object")
            return None
        return data

    def _session_token(self) -> str | None:
        auth = self.headers.get("Authorization", "")
        if auth.lower().startswith("bearer "):
            token = auth[7:].strip()
            if token:
                return token
        cookie_header = self.headers.get("Cookie")
        if cookie_header:
            try:
                jar = SimpleCookie()
                jar.load(cookie_header)
                morsel = jar.get(SESSION_COOKIE)
                if morsel and morsel.value:
                    return morsel.value
            except Exception:
                pass
        return None

    def _current_user(self) -> dict[str, Any] | None:
        token = self._session_token()
        if not token:
            return None
        return self.ctx.db.user_for_session(token)

    def _client_ip(self) -> str:
        """Client address used for login rate limiting.

        Behind Fly.io (or another reverse proxy) every connection seems to come from the
        proxy, so one person's failed attempts would lock everyone out. With
        MODDECK_TRUST_PROXY=1, trust the proxy's client headers instead.
        """
        if os.environ.get("MODDECK_TRUST_PROXY") == "1":
            fly_ip = self.headers.get("Fly-Client-IP", "").strip()
            if fly_ip:
                return fly_ip
            forwarded = self.headers.get("X-Forwarded-For", "")
            if forwarded:
                first = forwarded.split(",")[0].strip()
                if first:
                    return first
        return self.client_address[0] if self.client_address else "unknown"

    def _is_https(self) -> bool:
        if os.environ.get("MODDECK_SECURE_COOKIES") == "1":
            return True
        forwarded = self.headers.get("X-Forwarded-Proto", "")
        return forwarded.split(",")[0].strip().lower() == "https"

    def _session_cookie(self, token: str, max_age: int) -> str:
        parts = [f"{SESSION_COOKIE}={token}", "Path=/", "HttpOnly", "SameSite=Lax", f"Max-Age={max_age}"]
        if self._is_https():
            parts.append("Secure")
        return "; ".join(parts)

    def _clear_cookie(self) -> str:
        parts = [f"{SESSION_COOKIE}=", "Path=/", "HttpOnly", "SameSite=Lax", "Max-Age=0"]
        if self._is_https():
            parts.append("Secure")
        return "; ".join(parts)

    @staticmethod
    def _query_one(query: dict[str, list[str]], key: str, default: str = "") -> str:
        values = query.get(key)
        return values[0] if values else default

    def _dispatch(self, method: str, router) -> None:
        self._response_started = False
        try:
            router()
        except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
            self.close_connection = True
        except Exception:
            traceback.print_exc()
            if not self._response_started:
                try:
                    self._json(500, {"error": "Something went wrong on the server. Please try again."}, close=True)
                except Exception:
                    self.close_connection = True
            else:
                self.close_connection = True

    # -- HTTP verbs ---------------------------------------------------------

    def do_GET(self) -> None:
        self._dispatch("GET", self._route_get)

    def do_HEAD(self) -> None:
        self._dispatch("HEAD", self._route_get)

    def do_POST(self) -> None:
        self._dispatch("POST", self._route_post)

    def do_DELETE(self) -> None:
        self._dispatch("DELETE", self._route_delete)

    def do_OPTIONS(self) -> None:
        self._response_started = True
        self.send_response(204)
        self.send_header("Allow", "GET, HEAD, POST, DELETE, OPTIONS")
        self.send_header("Content-Length", "0")
        self._security_headers()
        self.end_headers()

    # -- GET routes ---------------------------------------------------------

    def _route_get(self) -> None:
        path, query = self._url()

        if path == "/api/health":
            self._json(200, {"ok": True, "app": APP_NAME, "version": APP_VERSION, "liveClients": self.ctx.broker.subscriber_count()})
            return
        if path == "/api/app-info":
            self._json(200, self.ctx.app_info())
            return
        if path == "/api/auth/me":
            self._json(200, {"user": self._current_user()})
            return
        if path == "/api/stats":
            stats = self.ctx.db.stats()
            stats["liveClients"] = self.ctx.broker.subscriber_count()
            self._json(200, stats)
            return
        if path == "/api/events":
            self._handle_events()
            return
        if path == "/api/mods":
            self._handle_list_mods(query)
            return

        match = re.fullmatch(r"/api/mods/([A-Za-z0-9_-]+)", path)
        if match:
            mod = self.ctx.db.get_mod(match.group(1))
            if not mod:
                self._error(404, "Mod not found")
                return
            self._json(200, {"mod": mod})
            return

        match = re.fullmatch(r"/api/mods/([A-Za-z0-9_-]+)/download", path)
        if match:
            self._handle_download(match.group(1))
            return

        if path.startswith("/api/"):
            self._error(404, "Not found")
            return

        # Static website & downloads
        if path == "/downloads":
            self._static_file(self.ctx.downloads_dir, "ModdeckDesktop.exe", download=True)
            return
        if path.startswith("/downloads/"):
            rel = path[len("/downloads/"):]
            self._static_file(self.ctx.downloads_dir, rel, download=True)
            return
        if path == "/":
            self._static_file(self.ctx.web_dir, "index.html")
            return
        self._static_file(self.ctx.web_dir, path.lstrip("/"))

    def _handle_list_mods(self, query: dict[str, list[str]]) -> None:
        q = clean_single_line(self._query_one(query, "q"), 80)
        game = clean_single_line(self._query_one(query, "game"), 60)
        sort = self._query_one(query, "sort", "new").lower()
        if sort not in {"new", "trending", "downloads"}:
            sort = "new"
        user_id: str | None = None
        if self._query_one(query, "mine") in {"1", "true", "yes"}:
            user = self._current_user()
            if not user:
                self._error(401, "Sign in to see your uploads")
                return
            user_id = user["id"]
        mods = self.ctx.db.list_mods(q=q, game=game, sort=sort, user_id=user_id)
        self._json(200, {"mods": mods, "total": len(mods), "games": self.ctx.db.game_counts()})

    def _handle_events(self) -> None:
        last_event_id: int | None = None
        raw_last = self.headers.get("Last-Event-ID") or self._query_one(dict(urllib.parse.parse_qs(urllib.parse.urlsplit(self.path).query)), "lastEventId")
        if raw_last:
            try:
                parsed = int(raw_last)
                if parsed >= 0:
                    last_event_id = parsed
            except (TypeError, ValueError):
                last_event_id = None

        self._response_started = True
        self.close_connection = True
        subscriber = self.ctx.broker.subscribe(last_event_id)
        try:
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream; charset=utf-8")
            self.send_header("Cache-Control", "no-cache, no-transform")
            self.send_header("Connection", "keep-alive")
            self.send_header("X-Accel-Buffering", "no")
            self._security_headers()
            self.end_headers()
            if self.command == "HEAD":
                return
            self.wfile.write(b"retry: 2500\n\n")
            self.wfile.flush()
            while True:
                try:
                    event = subscriber.get(timeout=12)
                except queue.Empty:
                    self.wfile.write(b": ping\n\n")
                    self.wfile.flush()
                    continue
                payload = json.dumps(event["data"], ensure_ascii=False, separators=(",", ":"))
                frame = f"id: {event['id']}\ndata: {payload}\n\n".encode("utf-8")
                self.wfile.write(frame)
                self.wfile.flush()
        except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError, OSError, ValueError):
            pass
        finally:
            self.ctx.broker.unsubscribe(subscriber)

    def _handle_download(self, mod_id: str) -> None:
        mod = self.ctx.db.get_mod(mod_id)
        if not mod:
            self._error(404, "Mod not found")
            return
        stored_name = self.ctx.db.get_stored_name(mod_id)
        path: Path | None = None
        if stored_name:
            candidate = (self.ctx.uploads_dir / stored_name).resolve()
            try:
                candidate.relative_to(self.ctx.uploads_dir.resolve())
                if candidate.is_file():
                    path = candidate
            except ValueError:
                path = None
        if path is None:
            self._error(404, "The mod file is missing from the server")
            return
        filename = mod["filename"]
        encrypted = False
        file_salt = b""
        try:
            handle = path.open("rb")
            encrypted = handle.read(len(UPLOAD_MAGIC)) == UPLOAD_MAGIC
            if encrypted:
                file_salt = handle.read(FILE_SALT_BYTES)
                if len(file_salt) != FILE_SALT_BYTES:
                    handle.close()
                    self._error(500, "The stored mod file is damaged")
                    return
                file_size = int(mod["sizeBytes"])
            else:
                handle.seek(0)
                file_size = os.fstat(handle.fileno()).st_size
        except OSError:
            self._error(404, "The mod file is missing from the server")
            return
        with handle:
            self._response_started = True
            self.send_response(200)
            ctype = "application/zip" if (encrypted or path.suffix.lower() == ".zip") and filename.lower().endswith(".zip") else "application/octet-stream"
            self.send_header("Content-Type", ctype)
            self.send_header("Content-Length", str(file_size))
            self.send_header("Content-Disposition", content_disposition(filename))
            self.send_header("Cache-Control", "no-store")
            self.send_header("Accept-Ranges", "none")
            self._security_headers()
            self.end_headers()
            if self.command == "HEAD":
                return
            downloads = self.ctx.db.increment_download(mod_id)
            if downloads is not None:
                self.ctx.broker.publish("mod:download", id=mod_id, downloads=downloads)
            try:
                if not encrypted:
                    shutil.copyfileobj(handle, self.wfile, length=64 * 1024)
                    return
                sent = 0
                chunk_index = 0
                while True:
                    header = handle.read(4)
                    if not header:
                        break
                    if len(header) != 4:
                        raise ValueError("Encrypted mod file has a truncated chunk header")
                    sealed_len = struct.unpack(">I", header)[0]
                    if sealed_len < AEAD_TAG_BYTES or sealed_len > FILE_CHUNK_BYTES + AEAD_TAG_BYTES:
                        raise ValueError("Encrypted mod file has an unexpected chunk size")
                    sealed = handle.read(sealed_len)
                    if len(sealed) != sealed_len:
                        raise ValueError("Encrypted mod file has a truncated chunk")
                    plain = self.ctx.box.open_file_chunk(sealed, file_salt, chunk_index)
                    chunk_index += 1
                    sent += len(plain)
                    self.wfile.write(plain)
                if sent != file_size:
                    raise ValueError("Encrypted mod file does not match its recorded size")
            except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
                self.close_connection = True
            except Exception:
                traceback.print_exc()
                self.close_connection = True

    def _resolve_mod_file(self, mod_id: str) -> Path | None:
        stored_name = self.ctx.db.get_stored_name(mod_id)
        if not stored_name:
            return None
        uploads = self.ctx.uploads_dir.resolve()
        try:
            resolved = (uploads / stored_name).resolve()
            resolved.relative_to(uploads)
        except (ValueError, OSError):
            return None
        return resolved if resolved.is_file() else None

    # -- static files -------------------------------------------------------

    def _static_file(self, base_dir: Path, relative: str, download: bool = False) -> None:
        if "\x00" in relative:
            self._error(400, "Bad path")
            return
        relative = posixpath.normpath("/" + relative).lstrip("/")
        if not relative or relative.startswith(".."):
            self._error(404, "Not found")
            return
        base = base_dir.resolve()
        target = (base / relative).resolve()
        try:
            target.relative_to(base)
        except ValueError:
            self._error(404, "Not found")
            return
        if target.is_dir():
            target = target / "index.html"
            try:
                target.resolve().relative_to(base)
            except ValueError:
                self._error(404, "Not found")
                return
        if not target.is_file():
            self._error(404, "Not found")
            return
        try:
            stat = target.stat()
            ctype = MIME_TYPES.get(target.suffix.lower()) or mimetypes.guess_type(target.name)[0] or "application/octet-stream"
            self._response_started = True
            self.send_response(200)
            self.send_header("Content-Type", ctype)
            self.send_header("Content-Length", str(stat.st_size))
            self.send_header("Last-Modified", formatdate(stat.st_mtime, usegmt=True))
            if target.suffix.lower() in {".woff2", ".woff", ".ttf", ".png", ".jpg", ".jpeg", ".webp", ".svg", ".ico"}:
                self.send_header("Cache-Control", "public, max-age=86400")
            else:
                self.send_header("Cache-Control", "no-cache")
            if target.suffix.lower() == ".html":
                self.send_header("Content-Security-Policy", CONTENT_SECURITY_POLICY)
            if download or target.suffix.lower() == ".exe":
                self.send_header("Content-Disposition", content_disposition(target.name))
            self._security_headers()
            self.end_headers()
            if self.command != "HEAD":
                with target.open("rb") as handle:
                    shutil.copyfileobj(handle, self.wfile, length=64 * 1024)
        except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
            self.close_connection = True
        except OSError:
            traceback.print_exc()
            if not self._response_started:
                self._error(500, "Could not read the file")

    # -- POST routes --------------------------------------------------------

    def _route_post(self) -> None:
        path, query = self._url()

        if path == "/api/auth/register":
            self._handle_register()
            return
        if path == "/api/auth/login":
            self._handle_login()
            return
        if path == "/api/auth/logout":
            self._handle_logout()
            return
        if path == "/api/mods":
            self._handle_upload(query)
            return

        # Drain small bodies for unknown routes so keep-alive stays healthy.
        if path.startswith("/api/"):
            self._drain_body()
            self._error(404, "Not found")
            return
        self._drain_body()
        self._error(404, "Not found")

    def _drain_body(self) -> None:
        try:
            length = int(self.headers.get("Content-Length", "0"))
        except ValueError:
            length = 0
        if 0 < length <= 1024 * 1024:
            try:
                self.rfile.read(length)
            except Exception:
                pass
        elif length > 1024 * 1024:
            self.close_connection = True

    def _login_rate_limited(self, key: str) -> bool:
        lock: threading.Lock = self.server.login_lock  # type: ignore[attr-defined]
        attempts: dict[str, deque] = self.server.login_attempts  # type: ignore[attr-defined]
        cutoff = time.time() - 300
        with lock:
            bucket = attempts.setdefault(key, deque())
            while bucket and bucket[0] < cutoff:
                bucket.popleft()
            return len(bucket) >= 12

    def _record_login_failure(self, key: str) -> None:
        lock: threading.Lock = self.server.login_lock  # type: ignore[attr-defined]
        attempts: dict[str, deque] = self.server.login_attempts  # type: ignore[attr-defined]
        with lock:
            attempts.setdefault(key, deque()).append(time.time())

    def _clear_login_failures(self, key: str) -> None:
        lock: threading.Lock = self.server.login_lock  # type: ignore[attr-defined]
        attempts: dict[str, deque] = self.server.login_attempts  # type: ignore[attr-defined]
        with lock:
            attempts.pop(key, None)

    def _handle_register(self) -> None:
        data = self._read_json()
        if data is None:
            return
        username = data.get("username", "")
        email = data.get("email", "")
        password = data.get("password", "")
        if not isinstance(username, str) or not USERNAME_RE.fullmatch(username.strip()):
            self._error(400, "Username must be 3-20 characters using letters, numbers, or underscores.", field="username")
            return
        username = username.strip()
        if not isinstance(email, str) or not EMAIL_RE.fullmatch(email.strip()) or len(email.strip()) > 254:
            self._error(400, "Enter a valid email address.", field="email")
            return
        email = email.strip().lower()
        if not isinstance(password, str) or len(password) < 8:
            self._error(400, "Password must be at least 8 characters long.", field="password")
            return
        if len(password) > 128:
            self._error(400, "Password is too long (128 characters max).", field="password")
            return
        taken = self.ctx.db.username_or_email_taken(username, email)
        if taken:
            field = "username" if "username" in taken else "email"
            self._error(409, taken, field=field)
            return
        try:
            user = self.ctx.db.create_user(username, email, password)
        except sqlite3.IntegrityError:
            self._error(409, "That username or email is already registered.", field="username")
            return
        token = self.ctx.db.create_session(user["id"])
        self._json(201, {"user": user}, extra_headers={"Set-Cookie": self._session_cookie(token, SESSION_DAYS * 86400)})

    def _handle_login(self) -> None:
        data = self._read_json()
        if data is None:
            return
        identifier = data.get("identifier", data.get("username", data.get("email", "")))
        password = data.get("password", "")
        if not isinstance(identifier, str) or not isinstance(password, str) or not identifier.strip() or not password:
            self._error(400, "Enter your username/email and password.")
            return
        identifier = identifier.strip()[:254]
        client_key = self._client_ip()
        if self._login_rate_limited(client_key):
            self._error(429, "Too many attempts. Wait a few minutes and try again.")
            return
        row = self.ctx.db.find_user_for_login(identifier)
        if not row or not verify_password(password, row["password_hash"]):
            self._record_login_failure(client_key)
            self._error(401, "Incorrect username/email or password.")
            return
        self._clear_login_failures(client_key)
        user = {
            "id": row["id"],
            "username": row["username"],
            "email": self.ctx.box.decrypt(row["email_enc"]),
            "createdAt": row["created_at"],
        }
        token = self.ctx.db.create_session(user["id"])
        self._json(200, {"user": user}, extra_headers={"Set-Cookie": self._session_cookie(token, SESSION_DAYS * 86400)})

    def _handle_logout(self) -> None:
        self._drain_body()
        token = self._session_token()
        if token:
            self.ctx.db.delete_session(token)
        self._json(200, {"ok": True}, extra_headers={"Set-Cookie": self._clear_cookie()})

    def _handle_upload(self, query: dict[str, list[str]]) -> None:
        user = self._current_user()
        if not user:
            self._error(401, "Sign in before uploading a mod.", close=True)
            return

        name = clean_single_line(self._query_one(query, "name"), 80)
        game = clean_single_line(self._query_one(query, "game"), 60)
        version = clean_single_line(self._query_one(query, "version") or "1.0.0", 24) or "1.0.0"
        summary = clean_single_line(self._query_one(query, "summary"), 200)
        description = clean_multiline(self._query_one(query, "description"), 2000)
        tags = parse_tags(self._query_one(query, "tags"))
        filename = clean_filename(self._query_one(query, "filename") or "mod.zip")

        def reject(field: str, message: str) -> None:
            self._error(400, message, field=field, close=True)

        if len(name) < 2:
            reject("name", "Give your mod a name (2-80 characters).")
            return
        if len(game) < 1:
            reject("game", "Tell people which game this mod is for.")
            return
        if not VERSION_RE.fullmatch(version):
            reject("version", "Version can use letters, numbers, dots, dashes, plus signs, and spaces.")
            return
        if len(summary) < 8:
            reject("summary", "Add a short summary (at least 8 characters) so people know what it does.")
            return
        if len(description) > 2000:
            reject("description", "Description is too long (2000 characters max).")
            return

        length_header = self.headers.get("Content-Length")
        if length_header is None:
            self._error(411, "Content-Length header is required for uploads.", close=True)
            return
        try:
            length = int(length_header)
        except ValueError:
            self._error(400, "Invalid Content-Length header.", close=True)
            return
        if length <= 0:
            self._error(400, "Choose a non-empty file to upload.", field="file", close=True)
            return
        if length > self.ctx.max_upload_bytes:
            limit_mb = self.ctx.max_upload_bytes // (1024 * 1024)
            self._error(413, f"That file is too large. The upload limit is {limit_mb} MB.", field="file", close=True)
            return

        mod_id = secrets.token_hex(12)
        ext = os.path.splitext(filename)[1].lower()
        ext = ext if re.fullmatch(r"\.[a-z0-9]{1,8}", ext) else ""
        tmp_path = self.ctx.uploads_dir / f".{mod_id}.uploading"
        final_path = self.ctx.uploads_dir / f"{mod_id}{ext}{UPLOAD_ENC_SUFFIX}"
        file_salt = secrets.token_bytes(FILE_SALT_BYTES)
        digest = hashlib.sha256()
        remaining = length
        chunk_index = 0
        try:
            with tmp_path.open("wb") as handle:
                handle.write(UPLOAD_MAGIC)
                handle.write(file_salt)
                while remaining > 0:
                    chunk = self.rfile.read(min(FILE_CHUNK_BYTES, remaining))
                    if not chunk:
                        raise ConnectionError("Client closed the upload early")
                    digest.update(chunk)
                    sealed = self.ctx.box.seal_file_chunk(chunk, file_salt, chunk_index)
                    handle.write(struct.pack(">I", len(sealed)))
                    handle.write(sealed)
                    chunk_index += 1
                    remaining -= len(chunk)
            os.replace(tmp_path, final_path)
        except Exception:
            try:
                tmp_path.unlink(missing_ok=True)
            except OSError:
                pass
            try:
                final_path.unlink(missing_ok=True)
            except OSError:
                pass
            self.close_connection = True
            if not self._response_started:
                self._error(400, "The upload was interrupted. Please try again.", field="file", close=True)
            return

        mod_record = {
            "id": mod_id,
            "user_id": user["id"],
            "name": name,
            "game": game,
            "version": version,
            "summary": summary,
            "description": description,
            "tags": tags,
            "filename": filename,
            "stored_name": final_path.name,
            "sizeBytes": length,
            "sha256": digest.hexdigest(),
            "createdAt": now_iso(),
        }
        try:
            self.ctx.db.insert_mod(mod_record)
        except Exception:
            try:
                final_path.unlink(missing_ok=True)
            except OSError:
                pass
            raise
        mod = self.ctx.db.get_mod(mod_id)
        self.ctx.broker.publish("mod:new", mod=mod)
        self._json(201, {"mod": mod})

    # -- DELETE routes ------------------------------------------------------

    def _route_delete(self) -> None:
        path, _query = self._url()
        match = re.fullmatch(r"/api/mods/([A-Za-z0-9_-]+)", path)
        if not match:
            self._drain_body()
            self._error(404, "Not found")
            return
        self._drain_body()
        user = self._current_user()
        if not user:
            self._error(401, "Sign in to manage your mods.")
            return
        mod_id = match.group(1)
        mod = self.ctx.db.get_mod(mod_id)
        if not mod:
            self._error(404, "Mod not found")
            return
        if mod["author"]["id"] != user["id"]:
            self._error(403, "You can only delete mods that you uploaded.")
            return
        file_path = self._resolve_mod_file(mod_id)
        deleted = self.ctx.db.delete_mod(mod_id, user["id"])
        if not deleted:
            self._error(404, "Mod not found")
            return
        if file_path:
            try:
                file_path.unlink(missing_ok=True)
            except OSError:
                pass
        self.ctx.broker.publish("mod:deleted", id=mod_id, mod=mod)
        self._json(200, {"ok": True, "id": mod_id})


# ---------------------------------------------------------------------------
# Server class / factory
# ---------------------------------------------------------------------------


class ModdeckHTTPServer(ThreadingHTTPServer):
    daemon_threads = True
    allow_reuse_address = True
    request_queue_size = 128

    def __init__(self, server_address: tuple[str, int], handler, ctx: AppContext):
        super().__init__(server_address, handler)
        self.ctx = ctx
        self.login_lock = threading.Lock()
        self.login_attempts: dict[str, deque] = {}


def make_server(
    host: str = "127.0.0.1",
    port: int = 8080,
    data_dir: Path | str | None = None,
    *,
    max_upload_bytes: int | None = None,
    web_dir: Path | str | None = None,
    downloads_dir: Path | str | None = None,
) -> ModdeckHTTPServer:
    data_path = Path(data_dir) if data_dir is not None else BASE_DIR / "data"
    upload_limit = max_upload_bytes if max_upload_bytes is not None else DEFAULT_MAX_UPLOAD_BYTES
    ctx = AppContext(
        data_dir=data_path,
        max_upload_bytes=upload_limit,
        web_dir=Path(web_dir) if web_dir is not None else WEB_DIR,
        downloads_dir=Path(downloads_dir) if downloads_dir is not None else DOWNLOADS_DIR,
    )

    class BoundHandler(ModdeckHandler):
        pass

    BoundHandler.ctx = ctx
    server = ModdeckHTTPServer((host, port), BoundHandler, ctx)
    return server


def local_ip_addresses() -> list[str]:
    addresses: set[str] = set()
    try:
        hostname = socket.gethostname()
        for info in socket.getaddrinfo(hostname, None, family=socket.AF_INET):
            ip = info[4][0]
            if not ip.startswith("127."):
                addresses.add(ip)
    except OSError:
        pass
    try:
        probe = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        probe.settimeout(0.3)
        probe.connect(("10.255.255.255", 1))
        ip = probe.getsockname()[0]
        if ip and not ip.startswith("127."):
            addresses.add(ip)
        probe.close()
    except OSError:
        pass
    return sorted(addresses)


def main(argv: list[str] | None = None) -> int:
    try:
        sys.stdout.reconfigure(encoding="utf-8", errors="replace")
    except Exception:
        pass

    parser = argparse.ArgumentParser(description="Moddeck - zero-dependency mod sharing server")
    parser.add_argument("--host", default=os.environ.get("MODDECK_HOST", "127.0.0.1"), help="Interface to bind (use 0.0.0.0 for your LAN)")
    parser.add_argument("--port", type=int, default=int(os.environ.get("MODDECK_PORT", "8080")), help="Port to listen on")
    parser.add_argument("--data-dir", default=os.environ.get("MODDECK_DATA_DIR", str(BASE_DIR / "data")), help="Where the database and uploaded mods live")
    parser.add_argument("--open", action="store_true", help="Open the website in your browser on startup")
    parser.add_argument("--max-upload-mb", type=int, default=int(os.environ.get("MODDECK_MAX_UPLOAD_MB", "300")), help="Maximum upload size in MB")
    args = parser.parse_args(argv)

    server = make_server(args.host, args.port, args.data_dir, max_upload_bytes=args.max_upload_mb * 1024 * 1024)
    port = server.server_address[1]
    shown_host = "localhost" if args.host in {"127.0.0.1", "0.0.0.0", "::"} else args.host
    url = f"http://{shown_host}:{port}"
    print("")
    print("  MODDECK is live")
    print(f"  Website:        {url}")
    print(f"  Desktop app:    {url}/#desktop")
    print(f"  Local network:  http://<your-ip>:{port}  (only reachable if bound to 0.0.0.0)")
    for ip in local_ip_addresses():
        if args.host in {"0.0.0.0", "::", ""}:
            print(f"                  http://{ip}:{port}")
    print(f"  Storage:        {Path(args.data_dir).resolve()}")
    key_source = f"{SECRET_KEY_ENV} environment secret" if os.environ.get(SECRET_KEY_ENV, "").strip() else str((server.ctx.data_dir / SECRET_KEY_FILE).resolve())
    print(f"  Encryption:     at rest (emails + mod files are encrypted; passwords are hashed)")
    print(f"  Encryption key: {key_source}")
    codespace = os.environ.get("CODESPACE_NAME", "").strip()
    codespace_domain = os.environ.get("GITHUB_CODESPACES_PORT_FORWARDING_DOMAIN", "").strip()
    if codespace and codespace_domain:
        print(f"  GitHub Codespace: https://{codespace}-{port}.{codespace_domain}")
    print("  Press Ctrl+C to stop.")
    print("")
    sys.stdout.flush()

    if args.open:
        threading.Timer(0.6, lambda: webbrowser.open(url)).start()
    try:
        server.serve_forever(poll_interval=0.25)
    except KeyboardInterrupt:
        print("\nStopping Moddeck...")
    finally:
        server.shutdown()
        server.server_close()
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
