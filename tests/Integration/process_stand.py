"""Run the integration scenario with built .NET apps on HTTP loopback and temporary SQLite."""
import argparse
import contextlib
import os
from pathlib import Path
import json
import re
import sqlite3
import subprocess
import sys
import tempfile
from types import SimpleNamespace

import yaml

from scenario import STAND, URLS, main as scenario

ROOT = STAND.parents[1]
APPS = {"tournament": ("Tournament", "Tournament"), "scores": ("Scores.Host", "Scores.Host"),
        "simulator": ("Simulator", "Simulator"), "results": ("Results", "Results")}
EXPRESSION = re.compile(r"\$\{([A-Z_]+)(:\?[^}]+|:-[^}]+)?\}")


def environment(name, directory, settings, base, demo):
    config = base["services"][name]["environment"] | demo.get("services", {}).get(name, {}).get("environment", {})
    projected = {}
    for key, value in config.items():
        if key in ("SSL_CERT_FILE", "ASPNETCORE_URLS") or key.startswith("ASPNETCORE_Kestrel__"):
            continue
        def setting(match):
            if match[1] in settings:
                return settings[match[1]]
            if match[2] and match[2].startswith(":-"):
                return match[2][2:]
            raise KeyError(match[1])
        value = EXPRESSION.sub(setting, str(value))
        for service, port in URLS.items():
            value = value.replace(f"https://{service}:8443", f"http://127.0.0.1:{port}")
        projected[key] = value.replace("/data/", directory.as_posix() + "/")
    projected["Logging__LogLevel__Microsoft"] = "Warning"
    projected["Urls"] = f"http://127.0.0.1:{URLS[name]}"
    return os.environ | projected


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--full", action="store_true")
    parser.add_argument("--configuration", default="Release")
    options = parser.parse_args()
    base = yaml.safe_load((ROOT / "compose.yml").read_text(encoding="utf-8"))
    demo = yaml.safe_load((ROOT / "compose.demo.yml").read_text(encoding="utf-8"))
    secrets = dict(line.split("=", 1) for line in (STAND / ".env").read_text().splitlines())
    with tempfile.TemporaryDirectory(prefix="math-stand-process-") as directory, contextlib.ExitStack() as stack:
        folder = Path(directory)
        names = APPS.keys() if options.full else ("tournament", "scores", "simulator")
        logs = {}
        processes = {}

        def start_all():
            for name in names:
                project, assembly = APPS[name]
                dll = ROOT / "src" / project / "bin" / options.configuration / "net10.0" / (assembly + ".dll")
                if not dll.is_file():
                    raise FileNotFoundError(dll)
                file = folder / (name + ".log")
                logs[name] = file
                env = environment(name, folder, secrets, base, demo)
                with file.open("ab") as stream:
                    process = subprocess.Popen([os.environ.get("DOTNET_HOST_PATH", "dotnet"), str(dll)],
                                               cwd=dll.parent, env=env, stdout=stream, stderr=subprocess.STDOUT)
                processes[name] = process
                stack.callback(stop, process)

        def restart():
            for process in processes.values():
                stop(process)
            start_all()

        start_all()
        try:
            scenario(SimpleNamespace(plain=True, frontend=False, full=options.full, restart_command=None, browser=False),
                     restart=restart)
            if options.full:
                with contextlib.closing(sqlite3.connect(folder / "results.db")) as db:
                    assert db.execute('SELECT COUNT(*) FROM "__EFMigrationsHistory"').fetchone()[0] > 0
                    assert db.execute('SELECT COUNT(*) FROM "InboxMessages"').fetchone()[0] > 0
                print("PASS: EF Core created the Results schema on clean SQLite")
            with contextlib.closing(sqlite3.connect(folder / "scores.db")) as db:
                rows = db.execute("SELECT Envelope FROM outbox "
                                  "WHERE json_extract(Envelope, '$.type') = 'ScoresReady'").fetchall()
            first = next(json.loads(payload) for (payload,) in rows if json.loads(payload)["gameId"] == "g1")
            assert len(first["data"]["appliedVerdicts"]) == 4, first
            assert first["data"]["rows"] == [{"teamId": "a", "score": 7}, {"teamId": "b", "score": 2}]
            print("PASS: ScoresReady includes both appeal verdicts and the expected final scores")
        except Exception:
            for name, file in logs.items():
                print(f"--- {name} ---\n{file.read_text(encoding='utf-8', errors='replace')[-4500:]}", file=sys.stderr)
            raise
        return 0

def stop(process):
    if process.poll() is None:
        process.kill()
    process.wait(timeout=10)


if __name__ == "__main__":
    sys.exit(main())
