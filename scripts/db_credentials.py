#!/usr/bin/env python3
"""Load MySQL credentials for Zoho maintenance scripts.

Never hardcode the password. Resolution order:

1. Environment: ZOHO_DB_PASSWORD (required for this path), optional
   ZOHO_DB_USER / ZOHO_DB_HOST / ZOHO_DB_NAME
2. /etc/zoho-db.env (KEY=VALUE, same names)
3. ConnectionStrings:MySql in /opt/zoho/appsettings.json, then
   /zoho/appsettings.Production.json

Raises RuntimeError if no password is found.
"""

from __future__ import annotations

import json
import os
import re

ENV_FILE = "/etc/zoho-db.env"
APPSETTINGS_CANDIDATES = (
    "/opt/zoho/appsettings.json",
    "/zoho/appsettings.Production.json",
)

_DEFAULT_HOST = "127.0.0.1"
_DEFAULT_USER = "zoho"
_DEFAULT_NAME = "zoho"


def _parse_env_file(path: str) -> dict[str, str]:
    values: dict[str, str] = {}
    with open(path) as f:
        for line in f:
            line = line.strip()
            if not line or line.startswith("#") or "=" not in line:
                continue
            k, v = line.split("=", 1)
            values[k.strip()] = v.strip().strip('"').strip("'")
    return values


def _parse_mysql_connection_string(cs: str) -> dict[str, str]:
    out: dict[str, str] = {}
    for part in cs.split(";"):
        part = part.strip()
        if not part or "=" not in part:
            continue
        k, v = part.split("=", 1)
        out[k.strip().lower()] = v
    mapped: dict[str, str] = {}
    if out.get("server"):
        mapped["host"] = out["server"]
    if out.get("user"):
        mapped["user"] = out["user"]
    if out.get("database"):
        mapped["database"] = out["database"]
    if "password" in out:
        mapped["password"] = out["password"]
    return mapped


def _load_json_with_comments(path: str) -> dict:
    with open(path) as f:
        raw = f.read()
    try:
        return json.loads(raw, strict=False)
    except json.JSONDecodeError:
        # .NET config allows // comments. Do not strip the "//" in https://.
        stripped = re.sub(r"(?m)(^|[^:])//.*?$", r"\1", raw)
        return json.loads(stripped, strict=False)


def load_db_credentials() -> dict[str, str]:
    creds: dict[str, str] = {
        "host": os.environ.get("ZOHO_DB_HOST", "").strip(),
        "user": os.environ.get("ZOHO_DB_USER", "").strip(),
        "password": os.environ.get("ZOHO_DB_PASSWORD", "").strip(),
        "database": os.environ.get("ZOHO_DB_NAME", "").strip(),
    }

    if os.path.exists(ENV_FILE):
        file_vals = _parse_env_file(ENV_FILE)
        for src, dest in (
            ("ZOHO_DB_HOST", "host"),
            ("ZOHO_DB_USER", "user"),
            ("ZOHO_DB_PASSWORD", "password"),
            ("ZOHO_DB_NAME", "database"),
        ):
            if not creds[dest] and file_vals.get(src):
                creds[dest] = file_vals[src].strip()

    if not creds["password"]:
        for path in APPSETTINGS_CANDIDATES:
            if not os.path.isfile(path):
                continue
            try:
                data = _load_json_with_comments(path)
            except (OSError, json.JSONDecodeError):
                continue
            cs = (data.get("ConnectionStrings") or {}).get("MySql") or ""
            parsed = _parse_mysql_connection_string(cs)
            if parsed.get("password"):
                for key in ("host", "user", "password", "database"):
                    if not creds[key] and parsed.get(key):
                        creds[key] = parsed[key]
                break

    if not creds["password"]:
        raise RuntimeError(
            "MySQL password not found. Set ZOHO_DB_PASSWORD, or put it in "
            f"{ENV_FILE}, or in ConnectionStrings:MySql under "
            "/opt/zoho/appsettings.json / /zoho/appsettings.Production.json"
        )

    creds["host"] = creds["host"] or _DEFAULT_HOST
    creds["user"] = creds["user"] or _DEFAULT_USER
    creds["database"] = creds["database"] or _DEFAULT_NAME
    return creds
