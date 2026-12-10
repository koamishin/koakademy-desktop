#!/usr/bin/env python3
"""
Resolve, validate, and export KoAkademy Desktop brand configuration from
brand.properties (plus optional white-label file / environment overrides).

Also optionally stamps app.manifest and Package.appxmanifest for build consistency.
"""

from __future__ import annotations

import argparse
import os
import re
import sys
import uuid
import xml.etree.ElementTree as ET
from pathlib import Path
from xml.sax.saxutils import escape as xml_escape

OFFICIAL_APP_ID = "Koamishin.KoAkademy"
OFFICIAL_UPGRADE_CODE = "6D4C2B9A-3E71-4F8B-A19E-5C2D84F1E7A3"
UPGRADE_NAMESPACE = uuid.UUID("9f0869a4-52d4-4be8-9e1a-12d3c4e5f6a7")

ENV_KEY_MAP = [
    ("BRAND_APP_ID", "brand.appId"),
    ("BRAND_APP_NAME", "brand.appName"),
    ("BRAND_SHORT_NAME", "brand.shortName"),
    ("BRAND_PUBLISHER", "brand.publisher"),
    ("BRAND_PUBLISHER_DISPLAY_NAME", "brand.publisherDisplayName"),
    ("BRAND_DESCRIPTION", "brand.description"),
    ("BRAND_COPYRIGHT", "brand.copyright"),
    ("BRAND_TAGLINE", "brand.tagline"),
    ("BRAND_WEBSITE_URL", "brand.websiteUrl"),
    ("BRAND_REPOSITORY_URL", "brand.repositoryUrl"),
    ("BRAND_SUPPORT_URL", "brand.supportUrl"),
    ("BRAND_UPDATE_REPO", "brand.updateRepo"),
    ("BRAND_UPGRADE_CODE", "brand.upgradeCode"),
    ("BRAND_AUMID", "brand.aumid"),
    ("BRAND_STORAGE_FOLDER", "brand.storageFolder"),
    ("BRAND_LOCKED_SERVER_URL", "brand.lockedServerUrl"),
    ("BRAND_ALLOW_SERVER_SWITCHING", "brand.allowServerSwitching"),
    ("BRAND_PRIMARY_HEX", "brand.defaultPrimaryHex"),
    ("BRAND_SUPPORT_EMAIL", "brand.supportEmail"),
    ("BRAND_SUPPORT_PHONE", "brand.supportPhone"),
    ("BRAND_ASSETS_DIR", "brand.assetsDir"),
    ("BRAND_VERSION", "brand.version"),
]


def parse_properties(text: str) -> dict[str, str]:
    result: dict[str, str] = {}
    for raw_line in text.splitlines():
        line = raw_line.strip()
        if not line or line.startswith("#") or line.startswith("!"):
            continue
        if "=" in line:
            k, v = line.split("=", 1)
        elif ":" in line:
            k, v = line.split(":", 1)
        else:
            continue
        key = k.strip()
        val = v.strip()
        if key:
            result[key] = val
    return result


def slugify(value: str) -> str:
    slug = re.sub(r"[^A-Za-z0-9]+", "", value.strip())
    return slug or "KoAkademy"


def normalize_guid(raw: str) -> str:
    cleaned = raw.strip().strip("{}").upper()
    return str(uuid.UUID(cleaned)).upper()


def stamp_manifests(repo_root: Path, props: dict[str, str], file_version: str | None) -> None:
    app_manifest = repo_root / "app.manifest"
    if app_manifest.is_file():
        ET.register_namespace("", "urn:schemas-microsoft-com:asm.v1")
        tree = ET.parse(app_manifest)
        root = tree.getroot()
        ns = {"asm": "urn:schemas-microsoft-com:asm.v1"}
        ident = root.find("asm:assemblyIdentity", ns)
        if ident is not None:
            ident.set("name", props["brand.appId"])
            if file_version:
                ident.set("version", file_version)
        desc = root.find("asm:description", ns)
        if desc is not None:
            desc.text = props["brand.description"]
        tree.write(app_manifest, encoding="utf-8", xml_declaration=True)

    appx_manifest = repo_root / "Package.appxmanifest"
    if appx_manifest.is_file():
        content = appx_manifest.read_text(encoding="utf-8")
        xml_app_id = xml_escape(props["brand.appId"], {'"': "&quot;"})
        xml_app_name = xml_escape(props["brand.appName"], {'"': "&quot;"})
        xml_pub_display = xml_escape(props["brand.publisherDisplayName"])
        xml_desc = xml_escape(props["brand.description"], {'"': "&quot;"})
        content = re.sub(
            r'(<Identity\b[^>]*\bName=")[^"]*(")',
            lambda m: f'{m.group(1)}{xml_app_id}{m.group(2)}',
            content,
            count=1,
        )
        if file_version:
            content = re.sub(
                r'(<Identity\b[^>]*\bVersion=")[^"]*(")',
                lambda m: f'{m.group(1)}{xml_escape(file_version)}{m.group(2)}',
                content,
                count=1,
            )
        content = re.sub(
            r"(<DisplayName>)[^<]*(</DisplayName>)",
            lambda m: f"{m.group(1)}{xml_escape(props['brand.appName'])}{m.group(2)}",
            content,
            count=1,
        )
        content = re.sub(
            r"(<PublisherDisplayName>)[^<]*(</PublisherDisplayName>)",
            lambda m: f"{m.group(1)}{xml_pub_display}{m.group(2)}",
            content,
            count=1,
        )
        content = re.sub(
            r'(<uap:VisualElements\b[^>]*\bDisplayName=")[^"]*(")',
            lambda m: f'{m.group(1)}{xml_app_name}{m.group(2)}',
            content,
            count=1,
        )
        content = re.sub(
            r'(<uap:VisualElements\b[^>]*\bDescription=")[^"]*(")',
            lambda m: f'{m.group(1)}{xml_desc}{m.group(2)}',
            content,
            count=1,
        )
        appx_manifest.write_text(content, encoding="utf-8")


def main() -> None:
    ap = argparse.ArgumentParser(description="Resolve KoAkademy Desktop brand configuration.")
    ap.add_argument("--base-file", type=Path, default=Path("brand.properties"), help="Upstream base brand.properties")
    ap.add_argument("--override-file", type=Path, default=None, help="Optional white-label school-brand.properties")
    ap.add_argument("--out-file", type=Path, default=None, help="Write merged effective brand.properties here")
    ap.add_argument("--github-output", type=Path, default=None, help="Append resolved outputs to GITHUB_OUTPUT")
    ap.add_argument("--stamp-manifests-root", type=Path, default=None, help="Stamp app.manifest & Package.appxmanifest in this repo root")
    ap.add_argument("--file-version", type=str, default=None, help="4-part version (e.g. 0.17.0.0) when stamping manifests")
    ap.add_argument("--require-whitelabel", action="store_true", help="Enforce white-label requirements (non-default appId/lockedServerUrl)")
    args = ap.parse_args()

    props: dict[str, str] = {}
    if args.base_file and args.base_file.is_file():
        props.update(parse_properties(args.base_file.read_text(encoding="utf-8")))

    overridden_keys: set[str] = set()
    if args.override_file and args.override_file.is_file():
        over = parse_properties(args.override_file.read_text(encoding="utf-8"))
        props.update(over)
        overridden_keys.update(over.keys())

    raw_bundle = os.environ.get("BRAND_PROPERTIES", "").strip()
    if raw_bundle:
        bundle = parse_properties(raw_bundle)
        props.update(bundle)
        overridden_keys.update(bundle.keys())

    for env_name, prop_key in ENV_KEY_MAP:
        val = os.environ.get(env_name, "").strip()
        if val:
            props[prop_key] = val
            overridden_keys.add(prop_key)

    app_name = props.get("brand.appName", "").strip() or "KoAkademy"
    publisher = props.get("brand.publisher", "").strip() or "Koamishin"
    app_id = props.get("brand.appId", "").strip() or OFFICIAL_APP_ID
    locked_url = props.get("brand.lockedServerUrl", "").strip()
    is_whitelabel = (app_id != OFFICIAL_APP_ID) or bool(locked_url) or (app_name != "KoAkademy")

    props["brand.appName"] = app_name
    props["brand.publisher"] = publisher
    props["brand.publisherDisplayName"] = props.get("brand.publisherDisplayName", "").strip() or publisher
    props["brand.appId"] = app_id

    if is_whitelabel:
        if "brand.description" not in overridden_keys:
            props["brand.description"] = f"Native Windows administrative workspace for {app_name}."
        if "brand.copyright" not in overridden_keys:
            props["brand.copyright"] = f"Copyright (c) {publisher}. All rights reserved."
        if "brand.aumid" not in overridden_keys:
            props["brand.aumid"] = app_id
        if "brand.storageFolder" not in overridden_keys:
            props["brand.storageFolder"] = slugify(app_name)
        if "brand.allowServerSwitching" not in overridden_keys and locked_url:
            props["brand.allowServerSwitching"] = "false"
        if "brand.upgradeCode" not in overridden_keys:
            props["brand.upgradeCode"] = str(uuid.uuid5(UPGRADE_NAMESPACE, app_id)).upper()
        if "brand.updateRepo" not in overridden_keys and os.environ.get("GITHUB_REPOSITORY"):
            props["brand.updateRepo"] = os.environ["GITHUB_REPOSITORY"]
        if "brand.repositoryUrl" not in overridden_keys and props.get("brand.updateRepo"):
            props["brand.repositoryUrl"] = f"https://github.com/{props['brand.updateRepo']}"
        if "brand.supportUrl" not in overridden_keys and props.get("brand.repositoryUrl"):
            props["brand.supportUrl"] = f"{props['brand.repositoryUrl'].rstrip('/')}/issues"
        if "brand.websiteUrl" not in overridden_keys:
            props["brand.websiteUrl"] = locked_url or props.get("brand.repositoryUrl") or "https://koamishin.org"

    # Normalize & validate UpgradeCode
    try:
        props["brand.upgradeCode"] = normalize_guid(props.get("brand.upgradeCode") or OFFICIAL_UPGRADE_CODE)
    except ValueError as exc:
        sys.exit(f"Invalid brand.upgradeCode: {exc}")

    # Validate white-label requirements
    if args.require_whitelabel:
        if not locked_url or not re.match(r"^https?://.+", locked_url):
            sys.exit("White-label builds require a valid brand.lockedServerUrl starting with http:// or https://.")
        if app_id == OFFICIAL_APP_ID:
            sys.exit("White-label builds must define a unique brand.appId (e.g. StJude.Portal) instead of Koamishin.KoAkademy.")
        if props["brand.upgradeCode"] == OFFICIAL_UPGRADE_CODE:
            sys.exit("White-label builds must use a unique brand.upgradeCode.")

    primary_hex = props.get("brand.defaultPrimaryHex", "#0F172A").strip() or "#0F172A"
    if not re.match(r"^#[0-9A-Fa-f]{6}$", primary_hex):
        sys.exit(f"Invalid brand.defaultPrimaryHex '{primary_hex}' (expected #RRGGBB).")
    props["brand.defaultPrimaryHex"] = primary_hex

    # Sanitize semicolons and double quotes which interfere with WiX DefineConstants / ISCC CLI defines
    for key in ("brand.appName", "brand.publisher", "brand.description", "brand.copyright"):
        val = props.get(key, "")
        if ";" in val or '"' in val:
            props[key] = val.replace(";", ",").replace('"', "'")

    if args.out_file:
        args.out_file.parent.mkdir(parents=True, exist_ok=True)
        lines = [f"{k}={props[k]}" for k in sorted(props.keys())]
        args.out_file.write_text("\n".join(lines) + "\n", encoding="utf-8")

    if args.stamp_manifests_root:
        stamp_manifests(args.stamp_manifests_root, props, args.file_version)

    updates_url = (
        f"https://github.com/{props['brand.updateRepo']}/releases"
        if props.get("brand.updateRepo")
        else props.get("brand.websiteUrl", "")
    )

    outputs = {
        "app_id": props["brand.appId"],
        "app_name": props["brand.appName"],
        "app_slug": slugify(props["brand.appName"]),
        "short_name": props.get("brand.shortName", "KOA"),
        "publisher": props["brand.publisher"],
        "description": props.get("brand.description", ""),
        "copyright": props.get("brand.copyright", ""),
        "website_url": props.get("brand.websiteUrl", ""),
        "repository_url": props.get("brand.repositoryUrl", ""),
        "support_url": props.get("brand.supportUrl", ""),
        "updates_url": updates_url,
        "update_repo": props.get("brand.updateRepo", ""),
        "upgrade_code": props["brand.upgradeCode"],
        "aumid": props.get("brand.aumid", props["brand.appId"]),
        "storage_folder": props.get("brand.storageFolder", "KoAkademyDesktop"),
        "locked_server_url": locked_url,
        "primary_color": primary_hex,
        "is_whitelabel": "true" if is_whitelabel else "false",
    }

    if args.github_output:
        with args.github_output.open("a", encoding="utf-8") as fh:
            for k, v in outputs.items():
                fh.write(f"{k}={v}\n")

    print(f"Resolved brand: {outputs['app_name']} by {outputs['publisher']} (AppId={outputs['app_id']}, UpgradeCode={outputs['upgrade_code']})")


if __name__ == "__main__":
    main()
