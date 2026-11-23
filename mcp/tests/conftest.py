"""Keep the audit trail of the tests out of the user's real audit log."""

import pytest


@pytest.fixture(autouse=True)
def _audit_log_in_tmp(tmp_path, monkeypatch):
    monkeypatch.setenv("NEXUS_AUDIT_LOG", str(tmp_path / "audit.jsonl"))


@pytest.fixture(autouse=True)
def _no_guard_probe(monkeypatch):
    """Most tests fake nexus_client.call with one canned answer; they skip the old-DLL probe.
    tests/test_guard_probe.py restores the real one."""
    import pml_dev
    monkeypatch.setattr(pml_dev, "ensure_guard", lambda: None)
