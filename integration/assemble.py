"""Merge pinned participant revisions on a temporary checkout for integration testing."""
from pathlib import Path
import subprocess

ROOT = Path(__file__).resolve().parent.parent
REVISIONS = {
    "service/tournament": "5f684a0764fb8b18a114be67ba3bcc5dca5d1f36",
    "service/scores": "fcac849a09faea8934469e1dcfec21374517f3ee",
    "feature/serviceResults": "7cfb879895b23c446e4fcd9dff66dc951617bef0",
}
KNOWN_CONFLICTS = {".github/workflows/ci.yml", ".gitignore", "MathTournament.sln", "README.md"}


def git(*args, check=True):
    return subprocess.run(["git", *args], cwd=ROOT, text=True, encoding="utf-8",
                          capture_output=True, check=check)


def merge(branch, revision):
    git("fetch", "--no-tags", "origin", branch)
    if git("merge-base", "--is-ancestor", revision, "FETCH_HEAD", check=False).returncode:
        raise RuntimeError(f"{revision} is not in the fetched history of {branch}")
    result = git("merge", "--no-ff", "--no-commit", revision, check=False)
    conflicts = set(git("diff", "--name-only", "--diff-filter=U").stdout.splitlines())
    if (result.returncode and not conflicts) or (conflicts - KNOWN_CONFLICTS):
        raise RuntimeError(result.stdout + result.stderr)

    for name in sorted(conflicts):
        incoming = git("show", f":3:{name}").stdout.splitlines()
        git("checkout", "--ours", "--", name)
        file = ROOT / name
        mine = file.read_text(encoding="utf-8-sig").splitlines()
        if name == "MathTournament.sln":
            existing = subprocess.check_output(["dotnet", "sln", name, "list"], cwd=ROOT, text=True)
            existing = {line.replace("\\", "/").strip() for line in existing.splitlines()}
            projects = [path for path in git("ls-files", "*.csproj").stdout.splitlines() if path not in existing]
            if projects:
                subprocess.run(["dotnet", "sln", name, "add", *projects], cwd=ROOT, check=True)
        else:
            if name == ".github/workflows/ci.yml":
                extra = [line for line in incoming if line.startswith("      - run: ") and line not in mine]
            elif name == ".gitignore":
                extra = [line for line in incoming if line.strip() and line not in mine]
            else:
                extra = [line for line in incoming if line.startswith("- [") and line not in mine]
            if extra:
                file.write_text("\n".join(mine + extra) + "\n", encoding="utf-8")
        git("add", "--", name)

    if git("rev-parse", "-q", "--verify", "MERGE_HEAD", check=False).returncode == 0:
        git("commit", "-m", f"Подключить {branch} для локальной проверки",
            "-m", "Цель\nСобрать стенд.\n\nИзменения\nДобавлен проверяемый снимок ветки.\n\nПроверка\nПроверены конфликты общих файлов.")
    print(f"{branch}: {revision[:7]}", flush=True)


if __name__ == "__main__":
    branch = git("branch", "--show-current").stdout.strip()
    if not branch.startswith("local/"):
        raise SystemExit("Run only from a clean local/* integration checkout.")
    if git("status", "--porcelain").stdout.strip():
        raise SystemExit("The integration checkout is dirty.")
    for name, commit in REVISIONS.items():
        merge(name, commit)
