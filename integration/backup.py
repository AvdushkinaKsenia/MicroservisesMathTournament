"""Offline snapshot of the four databases in the full demo stand."""
import argparse
from contextlib import closing
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import sqlite3
import subprocess
import tempfile
import uuid

ROOT = Path(__file__).resolve().parents[1]
SERVICES = ("tournament", "scores", "results", "simulator")


def docker(*args, **kwargs):
    return subprocess.run(["docker", *args], check=True, cwd=ROOT, timeout=180,
                          stdout=subprocess.PIPE, **kwargs).stdout.decode().strip()


def compose(project, *args):
    return docker("compose", "-p", project, "--env-file", "integration/.stand/.env", "-f", "compose.yml",
                  "-f", "compose.demo.yml", "--profile", "demo", "--profile", "results", *args)


def stopped(project):
    containers = {}
    for service in SERVICES:
        cid = compose(project, "ps", "-aq", service)
        if not cid or "\n" in cid:
            raise RuntimeError(f"Expected a single {service} container in {project}")
        state, image = docker("inspect", "-f", "{{.State.Status}} {{.Image}}", cid).split()
        if state not in ("created", "exited"):
            raise RuntimeError(f"{service} is {state}")
        containers[service] = (cid, image)
    return containers


def inspect_db(path):
    with closing(sqlite3.connect(path.resolve().as_uri() + '?mode=ro&immutable=1', uri=True)) as db:
        if db.execute("PRAGMA integrity_check").fetchall() != [('ok',)] or db.execute("PRAGMA foreign_key_check").fetchone():
            raise ValueError(f"Invalid database {path.name}")
        tables = sorted(row[0] for row in db.execute("SELECT name FROM sqlite_master WHERE type='table'"))
        if not tables:
            raise ValueError("Empty database")
        migrations = ([row[0] for row in db.execute("SELECT MigrationId FROM __EFMigrationsHistory ORDER BY 1")]
                      if "__EFMigrationsHistory" in tables else [])
        schema = db.execute("PRAGMA user_version").fetchone()[0]
    with path.open('rb') as data:
        return dict(sha256=hashlib.file_digest(data, 'sha256').hexdigest(), migrations=migrations,
                    user_version=schema, tables=tables)


def snapshot(directory, project):
    directory.mkdir(mode=0o700, parents=True, exist_ok=False)
    compose(project, 'stop', '-t', '45')
    containers = stopped(project)
    manifest = dict(created=datetime.now(timezone.utc).isoformat(), project=project, services={})
    for service, (cid, image) in containers.items():
        path = directory / (service + '.db')
        with tempfile.TemporaryDirectory() as work:
            docker('cp', cid + ':/data/.', work)
            source = Path(work) / path.name
            if not source.is_file() or source.is_symlink():
                raise RuntimeError(f"Missing database for {service}")
            # SQLite replays the copied WAL. Never open a live volume from the host.
            with closing(sqlite3.connect(source)) as db, closing(sqlite3.connect(path)) as target:
                db.backup(target)
                target.execute('PRAGMA journal_mode=DELETE')
        manifest['services'][service] = dict(image=image, database=inspect_db(path))
    if containers != stopped(project):
        raise RuntimeError("Stand changed during backup")
    (directory / 'manifest.json').write_text(json.dumps(manifest, indent=2), encoding='utf-8')
    print("Snapshot complete. Source remains stopped:", project)


def verify(directory):
    manifest = json.loads((directory / 'manifest.json').read_text(encoding='utf-8'))
    for service in SERVICES:
        saved = manifest['services'][service]['database']
        if inspect_db(directory / (service + '.db')) != saved:
            raise ValueError(f"Snapshot mismatch for {service}")
    return manifest


def restore(directory):
    saved = verify(directory)
    project = "restore-" + uuid.uuid4().hex[:16]
    print("Isolated project:", project, flush=True)
    compose(project, 'create', '--no-build', *SERVICES)
    for service, (cid, image) in stopped(project).items():
        if image != saved["services"][service]["image"]:
            raise RuntimeError(f"Restore the original image for {service} first")
        with (directory / (service + '.db')).open('rb') as db:
            docker("run", "--rm", "-i", "--network", "none", "--volumes-from", cid,
                   "--entrypoint", "/bin/sh", image, "-ec",
                   'set -C; test -z "$(ls -A /data)"; cat > "/data/$1.db"', "restore", service, stdin=db)
        with tempfile.TemporaryDirectory() as temp:
            path = Path(temp) / (service + '.db')
            docker("cp", cid + ":/data/" + path.name, str(path))
            if inspect_db(path) != saved["services"][service]["database"]:
                raise RuntimeError(f"Restore mismatch: {service}")
    print("Verified four databases. Project is stopped:", project)
    return project


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('action', choices=['snapshot','verify','restore'])
    parser.add_argument('directory', type=Path)
    parser.add_argument('--project', default=os.getenv('COMPOSE_PROJECT_NAME', 'math-tournament'))
    args = parser.parse_args()
    if args.action == 'snapshot':
        snapshot(args.directory, args.project)
    elif args.action == 'restore':
        restore(args.directory)
    else:
        verify(args.directory)
        print("Snapshot verified")
