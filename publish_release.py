"""Publish a Duskreach build as a patch release on GitHub (2026-12-13).

Usage (from any folder):
  python publish_release.py --notes notes.md                # publish build\\Duskreach as a new release
  python publish_release.py --notes notes.md --dry-run      # do everything except the upload
  python publish_release.py --kit                           # only rebuild the friends starter zip

What it does:
  1. copies the current launcher into the build folder (so players' launchers update themselves)
  2. refuses to publish if the Discord webhook appears in any shipped file (bugreport.cfg is never shipped)
  3. asks GitHub which chunks every earlier release already holds
  4. cuts the build into chunks with the launcher's own chunker; only new chunks are compressed and uploaded
  5. creates the release as a draft, uploads chunks + manifest.txt + notes.txt, then publishes it as latest
  6. checks that the public "latest" manifest is the new one, deletes the staging folder

Never delete old releases on GitHub: newer manifests point at chunks stored in older releases.
"""
import argparse
import datetime
import json
import mmap
import os
import re
import shutil
import subprocess
import sys
import time
import urllib.request
import zipfile

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = "DuskReach/Duskreach-releases"
GH = r"C:\Program Files\GitHub CLI\gh.exe"
LAUNCHER = os.path.join(HERE, "launcher", "DuskreachLauncher.exe")
BUILD = r"C:\Users\pridg\GraveveilPlaytest\build\Duskreach"
STAGING = r"C:\Users\pridg\GraveveilPlaytest\release-staging"
WEBHOOK_FILE = r"C:\Users\pridg\.graveveil\bugreport_webhook.txt"
KIT_ZIP = r"C:\Users\pridg\GraveveilPlaytest\Duskreach-starter.zip"


def gh(*args, capture=True):
    r = subprocess.run([GH, *args], capture_output=capture, text=True)
    if r.returncode != 0:
        raise SystemExit("gh " + " ".join(args[:3]) + " failed:\n" + (r.stderr or "") + (r.stdout or ""))
    return r.stdout if capture else ""


def secret_scan(build):
    hook = open(WEBHOOK_FILE, encoding="utf-8").read().strip().encode()
    token = hook.rstrip(b"/").split(b"/")[-1]
    needles = [n for n in (hook, token) if len(n) >= 20]
    for root, _, files in os.walk(build):
        for name in files:
            if name.lower() == "bugreport.cfg":
                continue
            p = os.path.join(root, name)
            if os.path.getsize(p) == 0:
                continue
            with open(p, "rb") as f, mmap.mmap(f.fileno(), 0, access=mmap.ACCESS_READ) as m:
                for n in needles:
                    if m.find(n) != -1:
                        raise SystemExit("STOP: the Discord webhook is inside " + p + ". Nothing was published.")
    print("secret scan: webhook not found in any shipped file")


def published_chunks():
    """sha -> 'url<TAB>offset<TAB>gzlen' for every chunk the current public release already serves."""
    # Ask the API for the latest tag (the /latest/download redirect can be cached for minutes after a publish).
    try:
        tag = json.loads(gh("api", f"repos/{REPO}/releases/latest"))["tag_name"]
        url = f"https://github.com/{REPO}/releases/download/{tag}/manifest.txt"
        text = urllib.request.urlopen(urllib.request.Request(url, headers={"User-Agent": "duskreach-publish"}), timeout=60).read().decode()
    except (Exception, SystemExit) as e:
        print("no earlier release manifest (" + str(e) + "): everything is new")
        return {}
    known = {}
    for line in text.splitlines():
        p = line.split("\t")
        if p[0] == "chunk" and len(p) >= 6:
            known.setdefault(p[1], "\t".join(p[3:6]))
    return known

def next_tag(existing_tags):
    base = "v" + datetime.date.today().strftime("%Y.%m.%d")
    if base not in existing_tags:
        return base
    i = 2
    while f"{base}-{i}" in existing_tags:
        i += 1
    return f"{base}-{i}"


def build_kit():
    """Starter zip for friends: launcher + bugreport.cfg (webhook). Shared privately by cODY, never on GitHub."""
    hook = open(WEBHOOK_FILE, encoding="utf-8").read().strip()
    readme = (
        "DUSKREACH - STARTER\r\n"
        "===================\r\n"
        "1. Unzip this folder somewhere with about 12 GB free (for example your Desktop).\r\n"
        "   Already have the old Duskreach folder? Put these two files into it instead: the launcher\r\n"
        "   reuses the game files you have and downloads only what changed.\r\n"
        "2. Double-click DuskreachLauncher.exe. The first time it downloads the game (about 2.4 GB).\r\n"
        "   If Windows says \"Windows protected your PC\", click More info, then Run anyway.\r\n"
        "3. From now on always start the game with DuskreachLauncher.exe. It checks for updates,\r\n"
        "   downloads only the changes, shows the patch notes and starts the game.\r\n"
        "Bug or idea? Press F12 in game.\r\n"
    )
    if os.path.exists(KIT_ZIP):
        os.remove(KIT_ZIP)
    with zipfile.ZipFile(KIT_ZIP, "w", zipfile.ZIP_DEFLATED) as z:
        z.write(LAUNCHER, "Duskreach/DuskreachLauncher.exe")
        z.writestr("Duskreach/bugreport.cfg", f'[bugreport]\nwebhook="{hook}"\n')
        z.writestr("Duskreach/README-FIRST.txt", readme)
    print("starter kit:", KIT_ZIP, round(os.path.getsize(KIT_ZIP) / 1048576, 1), "MB (share privately: it holds the webhook)")


def changelog(version, notes, skip_tag=None, keep=4):
    """Launcher changelog: this release plus the previous published ones, newest first (cODY: show up to 4)."""
    rels = [r for page in json.loads(gh("api", "--paginate", "--slurp", f"repos/{REPO}/releases")) for r in page]
    rels = [r for r in rels if not r.get("draft") and r["tag_name"] != skip_tag]
    rels.sort(key=lambda r: r.get("published_at") or r["created_at"], reverse=True)
    parts = [f"==== Version {version} ====\n\n{notes.strip()}\n"]
    for r in rels[:keep - 1]:
        day = (r.get("published_at") or r["created_at"])[:10]
        parts.append(f"==== Version {r['tag_name'][1:]} ({day}) ====\n\n{(r.get('body') or '').strip()}\n")
    return "\n\n".join(parts)


def refresh_latest_notes():
    """Rebuild notes.txt of the newest release with the changelog and re-upload it."""
    rel = json.loads(gh("api", f"repos/{REPO}/releases/latest"))
    tag = rel["tag_name"]
    os.makedirs(STAGING, exist_ok=True)
    p = os.path.join(STAGING, "notes.txt")
    open(p, "w", encoding="utf-8", newline="\n").write(changelog(tag[1:], rel.get("body") or "", skip_tag=tag))
    gh("release", "upload", tag, "--repo", REPO, "--clobber", p)
    shutil.rmtree(STAGING, ignore_errors=True)
    print("notes.txt of", tag, "now carries the changelog")


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--notes", help="patch notes (markdown/plain text)")
    ap.add_argument("--build", default=BUILD)
    ap.add_argument("--title", default="")
    ap.add_argument("--dry-run", action="store_true")
    ap.add_argument("--kit", action="store_true", help="only rebuild the friends starter zip")
    ap.add_argument("--refresh-notes", action="store_true", help="rebuild the latest release notes.txt changelog")
    a = ap.parse_args()
    if a.kit:
        build_kit()
        return
    if a.refresh_notes:
        refresh_latest_notes()
        return
    if not a.notes:
        raise SystemExit("--notes is required: every release carries a summary of the changes")
    notes = open(a.notes, encoding="utf-8").read().strip() + "\n"
    build = os.path.abspath(a.build)
    for need in ("Duskreach.exe", "Duskreach.pck"):
        if not os.path.exists(os.path.join(build, need)):
            raise SystemExit("missing " + need + " in " + build + " (export + Pack-Playtest first)")

    shutil.copy2(LAUNCHER, os.path.join(build, "DuskreachLauncher.exe"))
    secret_scan(build)

    known = published_chunks()
    tags = {r["tag_name"] for page in json.loads(gh("api", "--paginate", "--slurp", f"repos/{REPO}/releases")) for r in page}
    tag = next_tag(tags)
    version = tag[1:]
    print("release", tag, "| chunks already on GitHub:", len(known))

    if os.path.exists(STAGING):
        shutil.rmtree(STAGING)
    os.makedirs(STAGING)
    known_file = os.path.join(STAGING, "known.txt")
    open(known_file, "w").write("\n".join(known) + "\n")
    t0 = time.time()
    r = subprocess.run([LAUNCHER, "--make-manifest", build, STAGING, known_file])
    log = open(os.path.join(STAGING, "make-manifest.log")).read()
    if r.returncode != 0 or "OK" not in log:
        raise SystemExit("chunking failed:\n" + log)
    print(f"chunked in {time.time() - t0:.0f} s")

    base = f"https://github.com/{REPO}/releases/download/{tag}/"
    out = ["DUSKREACH-MANIFEST 1", "version\t" + version]
    total = 0
    reused = 0
    for line in open(os.path.join(STAGING, "manifest.partial"), encoding="utf-8").read().splitlines():
        p = line.split("\t")
        if p[0] == "chunk":
            if len(p) == 3:
                out.append(line + "\t" + known[p[1]])
                reused += int(p[2])
            else:
                out.append("\t".join(p[:3] + [base + p[3][1:]] + p[4:]))
            total += int(p[2])
        else:
            out.append(line)
    man = os.path.join(STAGING, "manifest.txt")
    open(man, "w", encoding="utf-8", newline="\n").write("\n".join(out) + "\n")
    body_txt = os.path.join(STAGING, "body.md")
    open(body_txt, "w", encoding="utf-8", newline="\n").write(notes)
    notes_txt = os.path.join(STAGING, "notes.txt")
    open(notes_txt, "w", encoding="utf-8", newline="\n").write(changelog(version, notes))
    new_files = sorted(os.path.join(STAGING, n) for n in os.listdir(STAGING) if n.startswith("pack-") and n.endswith(".bin"))
    up_mb = sum(os.path.getsize(f) for f in new_files) / 1048576
    print(f"game size {total / 1048576:.0f} MB | unchanged {reused / 1048576:.0f} MB | "
          f"update download for players who are up to date: {up_mb:.1f} MB in {len(new_files)} pack file(s)")
    if a.dry_run:
        print("dry run: nothing uploaded. Staging kept at", STAGING)
        return

    title = a.title or ("Duskreach " + version)
    gh("release", "create", tag, "--repo", REPO, "--draft", "--title", title, "--notes-file", body_txt)
    for i in range(0, len(new_files), 1):
        batch = new_files[i:i + 1]
        for attempt in range(4):
            r = subprocess.run([GH, "release", "upload", tag, "--repo", REPO, "--clobber", *batch], capture_output=True, text=True)
            if r.returncode == 0:
                break
            print("upload retry", attempt + 1, r.stderr.strip()[:200])
            time.sleep(10 * (attempt + 1))
        else:
            raise SystemExit("upload failed; the draft release " + tag + " was left unpublished")
        print(f"uploaded {i + 1}/{len(new_files)}")
    gh("release", "upload", tag, "--repo", REPO, "--clobber", notes_txt, man, LAUNCHER)
    gh("release", "edit", tag, "--repo", REPO, "--draft=false", "--latest")

    url = f"https://github.com/{REPO}/releases/latest/download/manifest.txt"
    for attempt in range(6):
        try:
            live = urllib.request.urlopen(urllib.request.Request(url, headers={"User-Agent": "duskreach-publish"}), timeout=30).read().decode()
            if ("version\t" + version) in live:
                print("verified: latest manifest is", version)
                break
        except Exception as e:
            print("verify retry:", e)
        time.sleep(5)
    else:
        print("WARNING: could not confirm the public manifest yet")
    with open(os.path.join(HERE, "releases.log"), "a", encoding="utf-8") as f:
        f.write(f"{datetime.datetime.now():%Y-%m-%d %H:%M} {tag} new_chunks={len(new_files)} upload_mb={up_mb:.1f}\n")
    shutil.rmtree(STAGING, ignore_errors=True)
    print("published", f"https://github.com/{REPO}/releases/tag/{tag}")


if __name__ == "__main__":
    main()
