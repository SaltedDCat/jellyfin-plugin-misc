"""Merge per-plugin manifest-entry.json files into a multi-plugin Jellyfin manifest.json."""
import argparse
import json
from pathlib import Path
import re

VERSION_RE = re.compile(r"^[0-9]+(?:\.[0-9]+){1,3}$")
PLUGIN_REQUIRED_FIELDS = ("guid", "name", "description", "overview", "owner", "category", "versions")
VERSION_REQUIRED_FIELDS = ("version", "targetAbi", "sourceUrl", "checksum", "timestamp")


def version_key(version: str) -> tuple[int, int, int, int]:
    if not VERSION_RE.fullmatch(version):
        raise ValueError(f"Invalid version string in manifest: {version!r}")
    parts = [int(p) for p in version.split(".")]
    while len(parts) < 4:
        parts.append(0)
    return (parts[0], parts[1], parts[2], parts[3])


def collect_entry_files(paths: list[Path]) -> list[Path]:
    files: list[Path] = []
    for path in paths:
        if not path.exists():
            continue
        if path.is_file():
            files.append(path)
        elif path.is_dir():
            for child in sorted(path.rglob("*.json")):
                if child.is_file():
                    files.append(child)
    return files


def validate_manifest(manifest: list[dict]) -> None:
    if not manifest:
        raise ValueError("Merged manifest is empty")
    for plugin in manifest:
        for field in PLUGIN_REQUIRED_FIELDS:
            if field not in plugin:
                raise ValueError(f"Plugin missing required field {field!r}: {plugin}")
        if not isinstance(plugin["versions"], list) or not plugin["versions"]:
            raise ValueError(f"Plugin {plugin['name']!r} has no versions")
        for ver in plugin["versions"]:
            for field in VERSION_REQUIRED_FIELDS:
                if field not in ver or not ver[field]:
                    raise ValueError(f"Version entry missing required field {field!r} in {plugin['name']!r}: {ver}")


def merge_manifests(existing_path: Path | None, entry_files: list[Path]) -> list[dict]:
    by_guid: dict[str, dict] = {}
    if existing_path and existing_path.is_file():
        content = existing_path.read_text(encoding="utf-8").strip()
        if content:
            existing = json.loads(content)
            for plugin in existing:
                guid = plugin["guid"].strip().lower()
                versions_map: dict[str, dict] = {}
                for ver in plugin.get("versions", []):
                    versions_map[ver["version"]] = ver
                by_guid[guid] = {
                    "guid": plugin["guid"],
                    "name": plugin["name"],
                    "description": plugin["description"],
                    "overview": plugin["overview"],
                    "owner": plugin["owner"],
                    "category": plugin["category"],
                    "_versions": versions_map,
                }

    for entry_file in entry_files:
        entry = json.loads(entry_file.read_text(encoding="utf-8"))
        guid = entry["guid"].strip().lower()
        ver_obj = entry["version"]
        ver_str = ver_obj["version"]
        incoming_key = version_key(ver_str)

        if guid not in by_guid:
            by_guid[guid] = {
                "guid": entry["guid"],
                "name": entry["name"],
                "description": entry["description"],
                "overview": entry["overview"],
                "owner": entry["owner"],
                "category": entry["category"],
                "_versions": {ver_str: ver_obj},
            }
            continue

        plugin = by_guid[guid]
        current_max = max((version_key(v) for v in plugin["_versions"]), default=None)
        if current_max is None or incoming_key >= current_max:
            plugin["guid"] = entry["guid"]
            plugin["name"] = entry["name"]
            plugin["description"] = entry["description"]
            plugin["overview"] = entry["overview"]
            plugin["owner"] = entry["owner"]
            plugin["category"] = entry["category"]
        plugin["_versions"][ver_str] = ver_obj

    manifest: list[dict] = []
    for plugin in by_guid.values():
        sorted_versions = sorted(
            plugin["_versions"].values(),
            key=lambda v: version_key(v["version"]),
            reverse=True,
        )
        manifest.append({
            "guid": plugin["guid"],
            "name": plugin["name"],
            "description": plugin["description"],
            "overview": plugin["overview"],
            "owner": plugin["owner"],
            "category": plugin["category"],
            "versions": sorted_versions,
        })

    manifest.sort(key=lambda p: (p["name"].lower(), p["guid"].lower()))
    validate_manifest(manifest)
    return manifest


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--existing", type=Path, default=None, help="Optional existing manifest.json")
    parser.add_argument("--entries", type=Path, nargs="*", default=[], help="manifest-entry.json files or directories")
    parser.add_argument("--output", type=Path, required=True, help="Output manifest.json path")
    args = parser.parse_args()

    entry_files = collect_entry_files(args.entries)
    manifest = merge_manifests(args.existing, entry_files)
    args.output.parent.mkdir(parents=True, exist_ok=True)
    args.output.write_text(json.dumps(manifest, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")


if __name__ == "__main__":
    main()
