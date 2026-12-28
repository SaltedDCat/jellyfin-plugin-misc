"""Discover plugins with VERSION and release.json and select ones needing release."""
import argparse
import json
import os
from pathlib import Path
import re
import subprocess
import sys

VERSION_RE = re.compile(r"^[0-9]+(?:\.[0-9]+){1,3}$")


def parse_and_validate_version(raw: str, plugin_dir: Path) -> str:
    version = raw.strip()
    if not VERSION_RE.fullmatch(version):
        raise ValueError(f"Invalid VERSION in {plugin_dir}/VERSION: {version!r}")
    parts = [int(part) for part in version.split(".")]
    if any(part > 65534 for part in parts):
        raise ValueError(f"Assembly version component exceeds 65534 in {plugin_dir}/VERSION: {version}")
    return ".".join(str(part) for part in parts)


def discover_plugins(repo_root: Path) -> list[dict]:
    plugins: list[dict] = []
    seen_slugs: dict[str, Path] = {}
    seen_guids: dict[str, Path] = {}

    for entry in sorted(repo_root.iterdir()):
        if not entry.is_dir() or entry.name.startswith("."):
            continue
        version_file = entry / "VERSION"
        release_file = entry / "release.json"
        if not (version_file.is_file() and release_file.is_file()):
            continue

        version = parse_and_validate_version(version_file.read_text(encoding="utf-8"), entry)
        config = json.loads(release_file.read_text(encoding="utf-8"))
        slug = config["slug"].strip()
        if not slug:
            raise ValueError(f"Empty slug in {release_file}")
        if slug in seen_slugs:
            raise ValueError(f"Duplicate plugin slug {slug!r}: {seen_slugs[slug]} and {entry}")
        seen_slugs[slug] = entry

        meta_path = entry / config["metaPath"]
        meta = json.loads(meta_path.read_text(encoding="utf-8"))
        guid = meta["guid"].strip().lower()
        if not guid:
            raise ValueError(f"Empty guid in {meta_path}")
        if guid in seen_guids:
            raise ValueError(f"Duplicate plugin guid {guid!r}: {seen_guids[guid]} and {entry}")
        seen_guids[guid] = entry

        plugins.append({
            "dir": entry.relative_to(repo_root).as_posix(),
            "slug": slug,
            "version": version,
            "tag": f"{slug}-v{version}",
            "needsJellyfinRefs": bool(config.get("needsJellyfinRefs", False)),
        })

    return plugins


def release_already_published(tag: str, repository: str) -> bool:
    result = subprocess.run(
        ["gh", "release", "view", tag, "-R", repository, "--json", "isDraft"],
        capture_output=True,
        text=True,
    )
    if result.returncode != 0:
        return False
    data = json.loads(result.stdout)
    return data.get("isDraft") is False


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, default=Path("."), help="Repository root directory")
    parser.add_argument("--plugin", default=os.environ.get("TARGET_PLUGIN", ""), help="Only consider this plugin slug")
    parser.add_argument("--force", action="store_true", help="Include plugins even if release already exists")
    parser.add_argument("--offline", "--skip-gh-check", dest="offline", action="store_true", help="Skip gh release existence checks")
    args = parser.parse_args()

    force = args.force or os.environ.get("FORCE", "").strip().lower() == "true"
    target_plugin = args.plugin.strip()
    repository = os.environ.get("GITHUB_REPOSITORY", "")

    if not args.offline and not force and not repository:
        raise ValueError("GITHUB_REPOSITORY must be set when checking GitHub releases")

    plugins = discover_plugins(args.root.resolve())
    if target_plugin:
        matched = [p for p in plugins if p["slug"] == target_plugin]
        if not matched:
            known = ", ".join(p["slug"] for p in plugins) or "(none)"
            raise ValueError(f"Unknown plugin slug {target_plugin!r}. Known slugs: {known}")
        plugins = matched

    selected: list[dict] = []
    for plugin in plugins:
        if force or args.offline:
            selected.append(plugin)
        elif release_already_published(plugin["tag"], repository):
            print(f"Skipping {plugin['slug']} ({plugin['tag']}): already published", file=sys.stderr)
        else:
            selected.append(plugin)

    matrix_json = json.dumps(selected, ensure_ascii=False, separators=(",", ":"))
    has_builds = "true" if selected else "false"

    github_output = os.environ.get("GITHUB_OUTPUT")
    if github_output:
        with open(github_output, "a", encoding="utf-8") as outputs:
            print(f"matrix={matrix_json}", file=outputs)
            print(f"has_builds={has_builds}", file=outputs)
    else:
        print(json.dumps({"matrix": selected, "has_builds": bool(selected)}, ensure_ascii=False, indent=2))


if __name__ == "__main__":
    main()
