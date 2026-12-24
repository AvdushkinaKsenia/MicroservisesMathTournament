"""Generate a private, disposable CA and distinct credentials for the local stand."""
import os
from pathlib import Path
import secrets
import shutil
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parent
DESTINATION = ROOT / ".stand"
TOKENS = """
ORGANIZER_TOKEN OPERATOR_TOKEN CAPTAIN_A_TOKEN CAPTAIN_B_TOKEN
TOURNAMENT_SCORES TOURNAMENT_RESULTS TOURNAMENT_SIMULATOR
SCORES_TOURNAMENT SCORES_OPERATOR
RESULTS_TOKEN RESULTS_OPERATOR
SIMULATOR_TOURNAMENT SIMULATOR_CONTEXT SIMULATOR_DELIVERY TEAM_SCORES CHECKING_SCORES
""".split()


def main():
    if DESTINATION.exists():
        print(f"Using existing {DESTINATION}")
        return
    password = secrets.token_urlsafe(32)
    with tempfile.TemporaryDirectory(prefix="math-stand-") as directory:
        folder = Path(directory)
        openssl = os.environ.get("OPENSSL", "openssl")

        def generate(*args):
            subprocess.run([openssl, *args], cwd=folder, check=True, stdout=subprocess.DEVNULL,
                           env=os.environ | {"STAND_PFX_PASSWORD": password})

        generate("req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "30",
                 "-subj", "/CN=Math Tournament local CA", "-keyout", "ca.key", "-out", "ca.crt",
                 "-addext", "basicConstraints=critical,CA:TRUE", "-addext", "keyUsage=critical,keyCertSign,cRLSign")
        artifacts = ["ca.crt", "frontend.crt", "frontend.key"]
        for host in ("tournament", "scores", "results", "simulator", "frontend"):
            (folder / "extensions.cnf").write_text(
                f"subjectAltName=DNS:{host},DNS:localhost,IP:127.0.0.1\n"
                "extendedKeyUsage=serverAuth\nbasicConstraints=critical,CA:FALSE\n", encoding="ascii")
            generate("req", "-new", "-newkey", "rsa:2048", "-nodes", "-subj", f"/CN={host}",
                     "-keyout", f"{host}.key", "-out", f"{host}.csr")
            generate("x509", "-req", "-in", f"{host}.csr", "-CA", "ca.crt", "-CAkey", "ca.key",
                     "-CAcreateserial", "-days", "30", "-extfile", "extensions.cnf", "-out", f"{host}.crt")
            if host != "frontend":
                generate("pkcs12", "-export", "-out", f"{host}.pfx", "-inkey", f"{host}.key",
                         "-in", f"{host}.crt", "-passout", "env:STAND_PFX_PASSWORD")
                artifacts.append(f"{host}.pfx")

        staging = Path(tempfile.mkdtemp(prefix=".stand-", dir=ROOT))
        try:
            for filename in artifacts:
                shutil.copyfile(folder / filename, staging / filename)
                # Container users need to read these individual bind mounts.
                (staging / filename).chmod(0o600 if filename.endswith(".key") else 0o644)
            settings = {name: secrets.token_urlsafe(32) for name in TOKENS} | {"TLS_PASSWORD": password}
            config = staging / ".env"
            config.touch(mode=0o600)
            config.write_text("".join(f"{key}={value}\n" for key, value in settings.items()), encoding="ascii")
            staging.rename(DESTINATION)
        finally:
            if staging.exists():
                shutil.rmtree(staging)
    print(f"Created {DESTINATION}")


if __name__ == "__main__":
    main()
