"""Build a single Jellyfin plugin package and its manifest-entry.json."""
import argparse
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
from urllib.parse import quote
from zipfile import ZIP_DEFLATED, ZipFile

VERSION_RE = re.compile(r"^[0-9]+(?:\.[0-9]+){1,3}$")


def parse_version(raw: str) -> str:
    version = raw.strip()
    if not VERSION_RE.fullmatch(version):
        raise ValueError(f"Invalid version format: {version!r}")
    parts = [int(part) for part in version.split(".")]
    if any(part > 65534 for part in parts):
        raise ValueError(f"Assembly version component exceeds 65534: {version}")
    return ".".join(str(part) for part in parts)


def build_msbuild_package(plugin_dir: Path, config: dict, meta: dict, version: str, archive: Path) -> None:
    project = plugin_dir / config["project"]
    jellyfin_dir = os.environ["JELLYFIN_DIR"]
    with tempfile.TemporaryDirectory() as temp:
        stamped = Path(temp, "meta.json")
        stamped.write_text(json.dumps(meta, ensure_ascii=False, indent=2), encoding="utf-8")
        subprocess.run([
            "dotnet", "msbuild", str(project), "-restore", "-t:PackagePlugin",
            "-p:Configuration=Release",
            f"-p:Version={version}",
            f"-p:AssemblyVersion={version}",
            f"-p:PackageMetadata={stamped}",
            f"-p:JellyfinDir={jellyfin_dir}",
            f"-p:OutputPath={temp}/build/",
        ], check=True)
        shutil.copyfile(Path(temp, "build", archive.name), archive)


def build_dotnet_zip(plugin_dir: Path, config: dict, meta: dict, version: str, archive: Path) -> None:
    project = plugin_dir / config["project"]
    test_project_rel = config.get("testProject")
    if test_project_rel:
        test_project = plugin_dir / test_project_rel
        subprocess.run(["dotnet", "restore", str(test_project), "--locked-mode"], check=True)
        subprocess.run([
            "dotnet", "build", str(test_project), "-c", "Release", "--no-restore",
            f"-p:Version={version}",
            f"-p:AssemblyVersion={version}",
        ], check=True)
        subprocess.run(["dotnet", "run", "--project", str(test_project), "-c", "Release", "--no-build"], check=True)

    with tempfile.TemporaryDirectory() as temp:
        build_dir = Path(temp, "build")
        subprocess.run(["dotnet", "restore", str(project), "--locked-mode"], check=True)
        subprocess.run([
            "dotnet", "build", str(project), "-c", "Release", "--no-restore",
            f"-p:Version={version}",
            f"-p:AssemblyVersion={version}",
            "-o", str(build_dir),
        ], check=True)

        with ZipFile(archive, "w", compression=ZIP_DEFLATED) as package:
            package.writestr("meta.json", json.dumps(meta, ensure_ascii=False, indent=2))
            for assembly in meta["assemblies"]:
                asm_path = build_dir / assembly
                if not asm_path.is_file():
                    raise FileNotFoundError(f"Expected assembly not found: {asm_path}")
                package.write(asm_path, arcname=assembly)
            for extra in config.get("extraFiles", []):
                extra_path = plugin_dir / extra
                if not extra_path.is_file():
                    raise FileNotFoundError(f"Expected extra file not found: {extra_path}")
                package.write(extra_path, arcname=extra_path.name)


def main() -> None:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--plugin-dir", type=Path, required=True, help="Path to plugin directory")
    parser.add_argument("--output-dir", type=Path, default=None, help="Output directory (defaults to RELEASE_DIR env var)")
    args = parser.parse_args()

    plugin_dir = args.plugin_dir.resolve()
    output_dir = args.output_dir if args.output_dir is not None else Path(os.environ["RELEASE_DIR"])
    output = output_dir.resolve()
    output.mkdir(parents=True, exist_ok=True)

    repository = os.environ["GITHUB_REPOSITORY"]
    server_url = os.environ.get("GITHUB_SERVER_URL", "https://github.com").rstrip("/")

    version = parse_version((plugin_dir / "VERSION").read_text(encoding="utf-8"))
    config = json.loads((plugin_dir / "release.json").read_text(encoding="utf-8"))
    meta = json.loads((plugin_dir / config["metaPath"]).read_text(encoding="utf-8"))
    meta["version"] = version

    slug = config["slug"]
    archive_prefix = config["archivePrefix"]
    tag = f"{slug}-v{version}"
    archive = output / f"{archive_prefix}-{version}.zip"

    build_mode = config["buildMode"]
    if build_mode == "msbuild-package-plugin":
        build_msbuild_package(plugin_dir, config, meta, version, archive)
    elif build_mode == "dotnet-build-zip":
        build_dotnet_zip(plugin_dir, config, meta, version, archive)
    else:
        raise ValueError(f"Unsupported buildMode: {build_mode!r}")

    required = set(config.get("requiredFiles", [])) | {"meta.json", *meta["assemblies"]}
    with ZipFile(archive) as package:
        names = set(package.namelist())
        missing = required - names
        if missing:
            raise ValueError(f"Plugin package {archive.name} missing required files: {sorted(missing)}")
        if package.testzip() is not None:
            raise ValueError(f"Plugin package {archive.name} failed integrity check")
        if json.loads(package.read("meta.json")) != meta:
            raise ValueError(f"Plugin package {archive.name} has mismatched meta.json")

    base = f"{server_url}/{repository}/releases"
    encoded_tag = quote(tag, safe="")
    entry = {
        "guid": meta["guid"],
        "name": meta["name"],
        "description": meta["description"],
        "overview": meta["description"],
        "owner": repository.split("/")[0],
        "category": config.get("category", "General"),
        "version": {
            "version": version,
            "targetAbi": meta["targetAbi"],
            "sourceUrl": f"{base}/download/{encoded_tag}/{archive.name}",
            "checksum": hashlib.md5(archive.read_bytes(), usedforsecurity=False).hexdigest(),
            "timestamp": datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
            "changelog": f"{base}/tag/{encoded_tag}",
        },
    }
    (output / "manifest-entry.json").write_text(
        json.dumps(entry, indent=2, ensure_ascii=False) + "\n",
        encoding="utf-8",
    )

    github_output = os.environ.get("GITHUB_OUTPUT")
    if github_output:
        with open(github_output, "a", encoding="utf-8") as outputs:
            print(f"tag={tag}", file=outputs)
            print(f"archive={archive.name}", file=outputs)
            print(f"slug={slug}", file=outputs)
            print(f"version={version}", file=outputs)


if __name__ == "__main__":
    main()
