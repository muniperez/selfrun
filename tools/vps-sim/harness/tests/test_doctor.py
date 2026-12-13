# SPDX-License-Identifier: MPL-2.0
import unittest

from support import FakeHost
from harness import doctor
from harness.system import Result

GIB = 1024 ** 3
SHORT_ROOT = "/" + "c" * 51  # <root>/.local/artifacts is 69 bytes
PY_OLD = Result(0, "3.9.6\n0\n")
PY_NEW = Result(0, "3.13.12\n1\n")


def healthy(**overrides):
    handlers = {
        ("sysctl", "-n", "kern.hv_support"): Result(0, "1\n"),
        ("sysctl", "-n", "hw.memsize"): Result(0, str(48 * GIB)),
        ("vm_stat",): Result(0, "Mach Virtual Memory Statistics: (page size of 16384 bytes)\n"
                                "Pages free: 262144.\nPages inactive: 262144.\nPages speculative: 0.\n"),
        ("/opt/homebrew/bin/limactl", "--version"): Result(0, "limactl version 2.3.0\n"),
        ("/usr/bin/python3",): PY_OLD,
        ("/opt/homebrew/bin/python3.13",): PY_NEW,
        ("/usr/bin/openssl", "version"): Result(0, "LibreSSL 3.3.6\n"),
        ("/opt/homebrew/opt/openssl@3/bin/openssl", "version"): Result(0, "OpenSSL 3.6.4 25 Aug 2026\n"),
        ("/usr/local/bin/docker", "version"): Result(0, "linux/arm64 29.8.2\n"),
        ("git", "-C", SHORT_ROOT, "rev-parse"): Result(0, SHORT_ROOT + "\n"),
        ("git", "-C", SHORT_ROOT, "check-ignore"): Result(0),
        ("df", "-P"): Result(0, "Filesystem 512-blocks Used Available Capacity Mounted on\n"
                                "/dev/disk3s5 1 1 1 96% /System/Volumes/Data\n"),
    }
    handlers.update(overrides.pop("handlers", {}))
    which = {"python3": "/usr/bin/python3", "python3.13": "/opt/homebrew/bin/python3.13",
             "limactl": "/opt/homebrew/bin/limactl", "openssl": "/usr/bin/openssl",
             "docker": "/usr/local/bin/docker"}
    which.update(overrides.pop("which", {}))
    executables = {"/usr/bin/python3", "/opt/homebrew/bin/python3.13", "/opt/homebrew/opt/openssl@3/bin/openssl"}
    executables = overrides.pop("executables", executables)
    host = FakeHost(handlers, which={k: v for k, v in which.items() if v}, executables=executables, **overrides)
    host.realpath = lambda path: path
    return host


def check(report, name):
    return [c for c in report.checks if c.name == name][0]


class DoctorTests(unittest.TestCase):
    def test_healthy_mac_passes_and_selects_tools_for_children(self):
        report = doctor.run_doctor(healthy(), SHORT_ROOT)
        self.assertFalse(report.failed, report.render())
        self.assertEqual(report.facts["python"], "/opt/homebrew/bin/python3.13")
        self.assertIn("default python3 is 3.9.6", check(report, "python").detail)
        self.assertEqual(report.facts["openssl_dir"], "/opt/homebrew/opt/openssl@3/bin")
        self.assertEqual(check(report, "openssl").status, doctor.WARN)
        self.assertIn("103 bytes", check(report, "socket paths").detail)

    def test_only_python39_fails(self):
        host = healthy(which={"python3.13": None}, executables={"/usr/bin/python3"})
        report = doctor.run_doctor(host, SHORT_ROOT)
        self.assertEqual(check(report, "python").status, doctor.FAIL)
        self.assertIn("hashlib.file_digest", check(report, "python").detail)

    def test_libressl_without_openssl3_fails_with_homebrew_hint(self):
        host = healthy(executables={"/usr/bin/python3", "/opt/homebrew/bin/python3.13"})
        result = check(doctor.run_doctor(host, SHORT_ROOT), "openssl")
        self.assertEqual(result.status, doctor.FAIL)
        self.assertIn("LibreSSL", result.detail)
        self.assertIn("/opt/homebrew/opt/openssl@3/bin", result.hint)

    def test_openssl3_first_on_path_is_ok(self):
        host = healthy(which={"openssl": "/opt/homebrew/opt/openssl@3/bin/openssl"})
        self.assertEqual(check(doctor.run_doctor(host, SHORT_ROOT), "openssl").status, doctor.OK)

    def test_missing_lima_unreachable_docker_and_non_mac_fail(self):
        host = healthy(which={"limactl": None}, machine="x86_64",
                       handlers={("/usr/local/bin/docker", "version"): Result(1, "", "Cannot connect")})
        report = doctor.run_doctor(host, SHORT_ROOT)
        for name in ("lima", "docker", "virtualization"):
            self.assertEqual(check(report, name).status, doctor.FAIL, name)

    def test_unverified_lima_version_warns(self):
        host = healthy(handlers={("/opt/homebrew/bin/limactl", "--version"): Result(0, "limactl version 2.4.1")})
        self.assertEqual(check(doctor.run_doctor(host, SHORT_ROOT), "lima").status, doctor.WARN)

    def test_long_checkout_fails_socket_preflight(self):
        root = SHORT_ROOT + "x"
        host = healthy(handlers={("git", "-C", root, "rev-parse"): Result(0, root + "\n"),
                                 ("git", "-C", root, "check-ignore"): Result(0)})
        result = check(doctor.run_doctor(host, root), "socket paths")
        self.assertEqual(result.status, doctor.FAIL)
        self.assertIn("max 69", result.hint)

    def test_unignored_artifacts_fail(self):
        host = healthy(handlers={("git", "-C", SHORT_ROOT, "check-ignore"): Result(1)})
        report = doctor.run_doctor(host, SHORT_ROOT)
        self.assertEqual(check(report, "checkout").status, doctor.FAIL)
        self.assertEqual(check(report, "socket paths").status, doctor.FAIL)

    def test_disk_thresholds_use_data_volume_free_space(self):
        cases = [((926 * GIB, 41 * GIB), doctor.WARN), ((926 * GIB, 15 * GIB), doctor.FAIL),
                 ((200 * GIB, 150 * GIB), doctor.OK)]
        for disk, expected in cases:
            result = check(doctor.run_doctor(healthy(disk=disk), SHORT_ROOT), "disk")
            self.assertEqual(result.status, expected, result.detail)
        warn = check(doctor.run_doctor(healthy(disk=(926 * GIB, 41 * GIB)), SHORT_ROOT), "disk")
        self.assertIn("/System/Volumes/Data", warn.detail)
        self.assertIn("138.9 GiB", warn.detail)
        self.assertIn("--registry-disk-gib", warn.hint)

    def test_low_total_ram_fails(self):
        host = healthy(handlers={("sysctl", "-n", "hw.memsize"): Result(0, str(8 * GIB))})
        self.assertEqual(check(doctor.run_doctor(host, SHORT_ROOT), "ram").status, doctor.FAIL)


def healthy_linux(**overrides):
    meminfo = "MemTotal:       16374340 kB\nMemFree:         1000000 kB\nMemAvailable:   14680064 kB\n"
    executables = set(doctor.LINUX_HOST_TOOLS) | {"/usr/bin/python3"}
    host = FakeHost({
        ("/usr/local/bin/limactl", "--version"): Result(0, "limactl version 2.3.0\n"),
        ("/usr/bin/python3",): PY_NEW,
        ("/usr/bin/openssl", "version"): Result(0, "OpenSSL 3.0.13 30 Jan 2024\n"),
        ("/usr/bin/docker", "version"): Result(0, "linux/amd64 28.0.4\n"),
        ("git", "-C", SHORT_ROOT, "rev-parse"): Result(0, SHORT_ROOT + "\n"),
        ("git", "-C", SHORT_ROOT, "check-ignore"): Result(0),
        ("df", "-P"): Result(0, "Filesystem 1024-blocks Used Available Capacity Mounted on\n/dev/root 1 1 1 40% /\n"),
    }, which={"python3": "/usr/bin/python3", "limactl": "/usr/local/bin/limactl", "openssl": "/usr/bin/openssl",
              "docker": "/usr/bin/docker"}, executables=overrides.pop("executables", executables),
        system="Linux", machine=overrides.pop("machine", "x86_64"), mac="", disk=(145 * GIB, 85 * GIB),
        files={"/proc/meminfo": meminfo}, kvm=overrides.pop("kvm", (12, None)), **overrides)
    host.realpath = lambda path: path
    return host


class LinuxDoctorTests(unittest.TestCase):
    def test_healthy_kvm_runner_passes_with_15_gib_threshold(self):
        report = doctor.run_doctor(healthy_linux(), SHORT_ROOT, doctor.Thresholds(min_total_ram_gib=15))
        self.assertFalse(report.failed, report.render())
        self.assertIn("/dev/kvm API 12", check(report, "virtualization").detail)
        self.assertEqual(report.facts["accelerator"], "kvm")
        self.assertEqual(check(report, "docker").status, doctor.OK)
        self.assertIn("14.0 GiB available", check(report, "ram").detail)
        # The default 16 GiB threshold rejects the ~15.6 GiB hosted runner.
        self.assertEqual(check(doctor.run_doctor(healthy_linux(), SHORT_ROOT), "ram").status, doctor.FAIL)

    def test_inaccessible_kvm_fails_without_tcg_fallback(self):
        host = healthy_linux(kvm=(None, "/dev/kvm: Permission denied"))
        result = check(doctor.run_doctor(host, SHORT_ROOT), "virtualization")
        self.assertEqual(result.status, doctor.FAIL)
        self.assertIn("Permission denied", result.detail)
        self.assertIn("TCG is refused", result.hint)

    def test_missing_qemu_fails(self):
        host = healthy_linux(executables=set(doctor.LINUX_HOST_TOOLS) - {"/usr/bin/qemu-img"})
        result = check(doctor.run_doctor(host, SHORT_ROOT), "virtualization")
        self.assertEqual(result.status, doctor.FAIL)
        self.assertIn("/usr/bin/qemu-img", result.detail)

    def test_linux_arm64_is_unsupported(self):
        result = check(doctor.run_doctor(healthy_linux(machine="aarch64"), SHORT_ROOT), "virtualization")
        self.assertEqual(result.status, doctor.FAIL)
        self.assertIn("Linux aarch64 is unsupported", result.detail)


if __name__ == "__main__":
    unittest.main()
