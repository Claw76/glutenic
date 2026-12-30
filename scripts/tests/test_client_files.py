"""Offline unit tests for scripts/client_files.py."""

from __future__ import annotations

import bz2
import hashlib
import io
import json
import sys
import tempfile
import unittest
import urllib.error
from pathlib import Path
from typing import Self
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[1]))

import client_files
from client_files import BootstrapError, decompress_bootstrap, fetch, fetch_bootstrap


class FakeResponse:
    def __init__(self, data: bytes) -> None:
        self._data = io.BytesIO(data)

    def read(self, size: int = -1) -> bytes:
        return self._data.read(size)

    def __enter__(self) -> Self:
        return self

    def __exit__(self, *args: object) -> bool:
        return False


class FakeHttp:
    def __init__(self, responses: dict[str, list[bytes | BaseException]]) -> None:
        self.queues = {url: list(items) for url, items in responses.items()}
        self.calls: list[str] = []

    def __call__(self, request: object, timeout: int = 0) -> FakeResponse:
        assert timeout == 30
        url = request.full_url  # type: ignore[attr-defined]
        self.calls.append(url)
        if not self.queues.get(url):
            raise AssertionError(f"unexpected request: {url}")
        item = self.queues[url].pop(0)
        if isinstance(item, BaseException):
            raise item
        return FakeResponse(item)


def http_error(url: str, code: int, reason: str) -> urllib.error.HTTPError:
    return urllib.error.HTTPError(url, code, reason, {}, io.BytesIO(b""))


def bootstrap_bytes() -> tuple[bytes, bytes, str]:
    raw = b"synthetic bootstrap VPK"
    return raw, bz2.compress(raw), hashlib.sha256(raw).hexdigest()


def compat_pin(digest: str, version: int = 9) -> dict[str, object]:
    return {"bootstrap_version": version, "bootstrap_sha256": digest}


class FetchTests(unittest.TestCase):
    def test_retries_transient_errors_with_backoff(self) -> None:
        url = "https://api.deadworks.net/api/bootstrap"
        http = FakeHttp(
            {
                url: [
                    http_error(url, 503, "Service Unavailable"),
                    http_error(url, 500, "Internal Server Error"),
                    b'{"ok": true}',
                ]
            }
        )
        sleeps: list[float] = []
        self.assertEqual(
            fetch(url, 1024, opener=http, sleep=sleeps.append), b'{"ok": true}'
        )
        self.assertEqual(sleeps, [1, 2])
        self.assertEqual(http.calls, [url, url, url])

    def test_does_not_retry_client_errors(self) -> None:
        url = "https://api.deadworks.net/api/bootstrap"
        http = FakeHttp({url: [http_error(url, 404, "Not Found")]})
        with self.assertRaisesRegex(BootstrapError, "HTTP 404 Not Found"):
            fetch(url, 1024, opener=http, sleep=lambda _: self.fail("slept"))
        self.assertEqual(http.calls, [url])

    def test_rejects_oversized_response_without_retrying(self) -> None:
        url = "https://api.deadworks.net/api/bootstrap"
        http = FakeHttp({url: [b"12345"]})
        with self.assertRaisesRegex(BootstrapError, "response exceeds 4 bytes"):
            fetch(url, 4, opener=http, sleep=lambda _: self.fail("slept"))
        self.assertEqual(http.calls, [url])

    def test_stops_after_three_failures(self) -> None:
        url = "https://api.deadworks.net/api/bootstrap"
        http = FakeHttp(
            {
                url: [
                    http_error(url, 500, "Internal Server Error"),
                    http_error(url, 500, "Internal Server Error"),
                    http_error(url, 500, "Internal Server Error"),
                    b"never fetched",
                ]
            }
        )
        sleeps: list[float] = []
        with self.assertRaisesRegex(BootstrapError, "HTTP 500 Internal Server Error"):
            fetch(url, 1024, opener=http, sleep=sleeps.append)
        self.assertEqual(sleeps, [1, 2])
        self.assertEqual(http.calls, [url, url, url])


class FetchBootstrapTests(unittest.TestCase):
    def test_prefers_manifest_download_url(self) -> None:
        raw, compressed, digest = bootstrap_bytes()
        manifest_url = client_files.MANIFEST_URL
        cdn_url = "https://cdn.deadworks.net/bootstrap/v/9.vpk.bz2"
        versioned_url = client_files.BOOTSTRAP_URL.format(9)
        manifest = json.dumps(
            {
                "version": 9,
                "sha256": digest,
                "download_url": cdn_url,
            }
        ).encode()
        http = FakeHttp(
            {
                manifest_url: [manifest],
                cdn_url: [compressed],
                versioned_url: [compressed],
            }
        )
        with tempfile.TemporaryDirectory() as tmp:
            directory = Path(tmp)
            path = fetch_bootstrap(
                directory,
                compat=compat_pin(digest),
                opener=http,
                sleep=lambda _: self.fail("slept"),
            )
            self.assertEqual(path, directory / "dw_bootstrap_v9.vpk")
            self.assertEqual(path.read_bytes(), raw)
            self.assertEqual(http.calls, [manifest_url, cdn_url])

            # A cached file that matches the pin needs no requests.
            cached_http = FakeHttp({})
            self.assertEqual(
                fetch_bootstrap(
                    directory,
                    compat=compat_pin(digest),
                    opener=cached_http,
                    sleep=lambda _: self.fail("slept"),
                ),
                path,
            )
            self.assertEqual(cached_http.calls, [])

    def test_falls_back_to_versioned_url_when_manifest_fails(self) -> None:
        raw, compressed, digest = bootstrap_bytes()
        manifest_url = client_files.MANIFEST_URL
        versioned_url = client_files.BOOTSTRAP_URL.format(9)
        http = FakeHttp(
            {
                manifest_url: [
                    http_error(manifest_url, 500, "Internal Server Error"),
                    http_error(manifest_url, 500, "Internal Server Error"),
                    http_error(manifest_url, 500, "Internal Server Error"),
                ],
                versioned_url: [compressed],
            }
        )
        sleeps: list[float] = []
        with tempfile.TemporaryDirectory() as tmp:
            path = fetch_bootstrap(
                Path(tmp),
                compat=compat_pin(digest),
                opener=http,
                sleep=sleeps.append,
            )
            self.assertEqual(path.read_bytes(), raw)
        self.assertEqual(sleeps, [1, 2])
        self.assertEqual(http.calls, [manifest_url] * 3 + [versioned_url])

    def test_ignores_manifest_for_a_newer_bootstrap(self) -> None:
        raw, compressed, digest = bootstrap_bytes()
        manifest_url = client_files.MANIFEST_URL
        newer_url = "https://cdn.deadworks.net/bootstrap/v/10.vpk.bz2"
        versioned_url = client_files.BOOTSTRAP_URL.format(9)
        manifest = json.dumps(
            {
                "version": 10,
                "sha256": "0" * 64,
                "download_url": newer_url,
            }
        ).encode()
        http = FakeHttp(
            {
                manifest_url: [manifest],
                newer_url: [b"must not download the newer bootstrap"],
                versioned_url: [compressed],
            }
        )
        with tempfile.TemporaryDirectory() as tmp:
            path = fetch_bootstrap(
                Path(tmp),
                compat=compat_pin(digest),
                opener=http,
                sleep=lambda _: self.fail("slept"),
            )
            self.assertEqual(path.read_bytes(), raw)
        self.assertEqual(http.calls, [manifest_url, versioned_url])

    def test_rejects_unsafe_manifest_url_and_wrong_hash(self) -> None:
        _, _, digest = bootstrap_bytes()
        manifest_url = client_files.MANIFEST_URL
        versioned_url = client_files.BOOTSTRAP_URL.format(9)
        wrong = bz2.compress(b"wrong bootstrap")
        manifest = json.dumps(
            {
                "version": 9,
                "sha256": digest,
                "download_url": "http://example.test/bootstrap.vpk.bz2",
            }
        ).encode()
        http = FakeHttp({manifest_url: [manifest], versioned_url: [wrong]})
        with tempfile.TemporaryDirectory() as tmp:
            directory = Path(tmp)
            with self.assertRaises(BootstrapError) as caught:
                fetch_bootstrap(
                    directory,
                    compat=compat_pin(digest),
                    opener=http,
                    sleep=lambda _: self.fail("slept"),
                )
            message = str(caught.exception)
            self.assertIn("unsafe download_url", message)
            self.assertIn("SHA-256 does not match", message)
            self.assertEqual(list(directory.iterdir()), [])

    def test_replaces_a_corrupt_cached_file(self) -> None:
        raw, compressed, digest = bootstrap_bytes()
        manifest_url = client_files.MANIFEST_URL
        versioned_url = client_files.BOOTSTRAP_URL.format(9)
        manifest = json.dumps(
            {
                "version": 9,
                "sha256": digest,
                "download_url": versioned_url,
            }
        ).encode()
        http = FakeHttp({manifest_url: [manifest], versioned_url: [compressed]})
        with tempfile.TemporaryDirectory() as tmp:
            directory = Path(tmp)
            cached = directory / "dw_bootstrap_v9.vpk"
            cached.write_bytes(b"corrupt")
            path = fetch_bootstrap(
                directory,
                compat=compat_pin(digest),
                opener=http,
                sleep=lambda _: self.fail("slept"),
            )
            self.assertEqual(path.read_bytes(), raw)
            self.assertEqual(list(directory.iterdir()), [path])

    def test_decompression_checks_format_and_size(self) -> None:
        self.assertEqual(decompress_bootstrap(bz2.compress(b"123")), b"123")
        with self.assertRaisesRegex(BootstrapError, "not valid bzip2"):
            decompress_bootstrap(b"not bzip2")
        with (
            mock.patch.object(client_files, "MAX_VPK_BYTES", 3),
            self.assertRaisesRegex(BootstrapError, "exceeds 3 bytes"),
        ):
            decompress_bootstrap(bz2.compress(b"1234"))


if __name__ == "__main__":
    unittest.main()
