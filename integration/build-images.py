"""Build the stand images from the assembled service revisions."""
import argparse
from pathlib import Path
import subprocess

ROOT = Path(__file__).resolve().parent.parent


def build(*args):
    subprocess.run(["docker", "build", *args], cwd=ROOT, check=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--results-image", help="Results image supplied by its maintainer, built on Debian with user app")
    args = parser.parse_args()
    build("-f", "integration/Dockerfile.tournament", "-t", "math-stand/tournament:app", ".")
    for service in ("scores", "simulator"):
        build("-f", "Dockerfile.scores", "--target", service, "-t", f"math-stand/{service}:app", ".")
    images = {name: f"math-stand/{name}:app" for name in ("tournament", "scores", "simulator")}
    if args.results_image:
        images["results"] = args.results_image
    for name, image in images.items():
        build("-f", "integration/Dockerfile.probe", "--build-arg", f"SERVICE_IMAGE={image}",
              "-t", f"math-stand/{name}:local", "integration")


if __name__ == "__main__":
    main()
