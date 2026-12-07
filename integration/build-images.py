"""Build the stand images from the assembled service revisions."""
from pathlib import Path
import subprocess

ROOT = Path(__file__).resolve().parent.parent


def build(*args):
    subprocess.run(["docker", "build", *args], cwd=ROOT, check=True)


def main():
    build("-f", "integration/Dockerfile.tournament", "-t", "math-stand/tournament:app", ".")
    for service in ("scores", "simulator"):
        build("-f", "Dockerfile.scores", "--target", service, "-t", f"math-stand/{service}:app", ".")
    # The Results runtime image already includes curl for the Compose health check.
    build("-f", "src/Results/Dockerfile", "-t", "math-stand/results:local", ".")
    for name in ("tournament", "scores", "simulator"):
        build("-f", "integration/Dockerfile.probe", "--build-arg", f"SERVICE_IMAGE=math-stand/{name}:app",
              "-t", f"math-stand/{name}:local", "integration")


if __name__ == "__main__":
    main()
