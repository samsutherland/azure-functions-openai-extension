"""Resolve and validate the matching Streeka extension package pair."""

import argparse
from pathlib import Path
import re
import xml.etree.ElementTree as ET
from zipfile import ZipFile


ROOT = Path(__file__).resolve().parents[2]
PROJECTS = {
    "Streeka.Azure.WebJobs.Extensions.OpenAI":
        "src/WebJobs.Extensions.OpenAI/WebJobs.Extensions.OpenAI.csproj",
    "Streeka.Azure.Functions.OpenAI.Extension":
        "src/Functions.Worker.Extensions.OpenAI/Functions.Worker.Extensions.OpenAI.csproj",
}


def release_version(root, mode, run_number):
    projects = [ET.parse(root / path) for path in PROJECTS.values()]
    versions = [project.findtext("./PropertyGroup/Version") for project in projects]
    if len(set(versions)) != 1 or not re.fullmatch(
        r"\d+\.\d+\.\d+-alpha-streeka\.\d+", versions[0] or ""
    ):
        raise ValueError("Both projects must declare the same Streeka prerelease version")
    if projects[1].findtext("./PropertyGroup/WebJobsVersion") != versions[0]:
        raise ValueError("The worker's WebJobsVersion must match the package version")
    if mode == "declared":
        return versions[0]
    if mode != "automatic" or not re.fullmatch(r"[1-9]\d*", run_number):
        raise ValueError("Automatic releases require a positive workflow run number")
    return f"{versions[0]}.ci.{run_number}"


def verify_packages(directory, version):
    expected = {f"{package}.{version}.nupkg": package for package in PROJECTS}
    packages = list(directory.glob("*.nupkg"))
    if {package.name for package in packages} != set(expected):
        raise ValueError("Release output must contain exactly the two matching packages")
    for package in packages:
        with ZipFile(package) as archive:
            specs = [name for name in archive.namelist() if name.endswith(".nuspec")]
            if len(specs) != 1:
                raise ValueError(f"Expected one manifest in {package.name}")
            manifest = ET.fromstring(archive.read(specs[0]))
            metadata = manifest.find("{*}metadata")
            if metadata is None or (
                metadata.findtext("{*}id"), metadata.findtext("{*}version")
            ) != (expected[package.name], version):
                raise ValueError(f"Incorrect package identity/version in {package.name}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    resolve = commands.add_parser("version")
    resolve.add_argument("mode", choices=["automatic", "declared"])
    resolve.add_argument("run_number")
    verify = commands.add_parser("verify")
    verify.add_argument("directory", type=Path)
    verify.add_argument("version")
    args = parser.parse_args()
    if args.command == "version":
        print(release_version(ROOT, args.mode, args.run_number))
    else:
        verify_packages(args.directory, args.version)
        print(f"Verified both packages at {args.version}")
