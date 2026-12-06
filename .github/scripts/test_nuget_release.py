import tempfile
import unittest
from pathlib import Path
from zipfile import ZipFile

from nuget_release import PROJECTS, release_version, verify_packages


class ReleaseTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.addCleanup(self.temp.cleanup)
        self.root = Path(self.temp.name)
        for path in PROJECTS.values():
            project = self.root / path
            project.parent.mkdir(parents=True)
            project.write_text(
                "<Project><PropertyGroup>"
                "<Version>0.19.0-alpha-streeka.12</Version>"
                "<WebJobsVersion>0.19.0-alpha-streeka.12</WebJobsVersion>"
                "</PropertyGroup></Project>"
            )

    def package_pair(self, version="0.19.0-alpha-streeka.12.ci.42"):
        for package in PROJECTS:
            with ZipFile(self.root / f"{package}.{version}.nupkg", "w") as archive:
                archive.writestr(
                    f"{package}.nuspec",
                    '<package xmlns="http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd">'
                    f"<metadata><id>{package}</id><version>{version}</version>"
                    "</metadata></package>",
                )
        return version

    def test_automatic_versions_are_unique_and_stable_for_reruns(self):
        self.assertEqual(release_version(self.root, "automatic", "42"),
                         "0.19.0-alpha-streeka.12.ci.42")
        self.assertEqual(release_version(self.root, "automatic", "43"),
                         "0.19.0-alpha-streeka.12.ci.43")
        self.assertEqual(release_version(self.root, "declared", "42"),
                         "0.19.0-alpha-streeka.12")

    def test_rejects_mismatched_project_and_host_versions(self):
        for field in ("Version", "WebJobsVersion"):
            with self.subTest(field=field):
                path = self.root / list(PROJECTS.values())[1]
                original = path.read_text()
                path.write_text(original.replace(
                    f"<{field}>0.19.0-alpha-streeka.12</{field}>",
                    f"<{field}>0.19.0-alpha-streeka.11</{field}>"))
                with self.assertRaises(ValueError):
                    release_version(self.root, "automatic", "42")
                path.write_text(original)

    def test_rejects_invalid_run_numbers(self):
        for number in ("", "0", "-1", "1;exit 0"):
            with self.subTest(number=number), self.assertRaises(ValueError):
                release_version(self.root, "automatic", number)

    def test_accepts_complete_matching_package_pair(self):
        verify_packages(self.root, self.package_pair())

    def test_rejects_missing_or_extra_packages(self):
        version = self.package_pair()
        extra = self.root / "unexpected.nupkg"
        extra.touch()
        with self.assertRaises(ValueError):
            verify_packages(self.root, version)
        extra.unlink()
        next(self.root.glob("*.nupkg")).unlink()
        with self.assertRaises(ValueError):
            verify_packages(self.root, version)

    def test_rejects_incorrect_manifest(self):
        version = self.package_pair()
        with ZipFile(next(self.root.glob("*.nupkg")), "w") as archive:
            archive.writestr("wrong.nuspec", "<package><metadata>"
                             "<id>Wrong.Package</id><version>wrong</version>"
                             "</metadata></package>")
        with self.assertRaises(ValueError):
            verify_packages(self.root, version)


if __name__ == "__main__":
    unittest.main()
