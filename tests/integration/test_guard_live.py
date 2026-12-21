"""Live checks of the Nexus guard and panel. They need a running, WRITABLE Nexus (graphical E3D, started with the
Panel button) and are skipped unless these environment variables are set:

  NEXUS_TEST_PANEL_COOKIE  value of the `nexus_panel` cookie. Click "Panel" in the NexusMCP form, then copy the
                           cookie from the browser dev tools (Application > Cookies). The nonce in the URL is
                           single-use and is spent by the browser, so the tests take the cookie instead.
  NEXUS_TEST_DB            name of a DESI database that is safe to write to (new sites go into it), as listed by
                           the panel / GET /api/Monitor/State, e.g. "PI/DESI/X".
Optional:
  NEXUS_TEST_ELEMENT       name of an existing element for the Blocked check (default: the first SITE found).

WARNING: the tests make NEXUS_TEST_DB writable (and switch the session to writable mode), create a uniquely named
site in it and save the work of that database. Point NEXUS_TEST_DB ONLY at a throwaway database. Every test ends
with /api/Guard/Panic, which leaves the session read-only with every database Blocked. The tests only delete the
site they created themselves, and refuse to run if a site with that name already exists.
Run:  python -m pytest tests/integration/test_guard_live.py -q
"""
import datetime
import json
import os
import urllib.error
import urllib.request

import pytest

BASE_URL = os.environ.get("NEXUS_URL", "http://localhost:5001").rstrip("/")
TOKEN = os.environ.get("NEXUS_TOKEN", "")
COOKIE = os.environ.get("NEXUS_TEST_PANEL_COOKIE", "")
TEST_DB = os.environ.get("NEXUS_TEST_DB", "")
SITE = "NXGUARDT13" + datetime.datetime.utcnow().strftime("%Y%m%d%H%M%S")

pytestmark = pytest.mark.skipif(
    not (COOKIE and TEST_DB),
    reason="set NEXUS_TEST_PANEL_COOKIE and NEXUS_TEST_DB (see the module docstring)")


def call(method, path, body=None, cookie=True, token=True, timeout=60):
    data = None if body is None else json.dumps(body).encode("utf-8")
    req = urllib.request.Request(BASE_URL + path, data=data, method=method)
    if data is not None:
        req.add_header("Content-Type", "application/json")
    if token and TOKEN:
        req.add_header("X-Nexus-Token", TOKEN)
    if cookie:
        req.add_header("Cookie", "nexus_panel=" + COOKIE)
    try:
        with urllib.request.urlopen(req, timeout=timeout) as resp:
            return resp.status, json.loads(resp.read().decode("utf-8"))
    except urllib.error.HTTPError as err:
        return err.code, json.loads(err.read().decode("utf-8") or "{}")


def run(script, ret=None):
    return call("POST", "/api/PML/Run", {"script": script, "return": ret or []}, cookie=False)


def set_db(db, state):
    status, body = call("POST", "/api/Guard/Set", {"db": db, "state": state})
    assert status == 200 and body["Success"] is True, (status, body)


def other_dbs():
    status, body = call("GET", "/api/Monitor/State")
    assert status == 200, (status, body)
    return [d["name"] for d in body["Data"]["databases"]]


@pytest.fixture(autouse=True)
def fresh_guard():
    """Writable mode on, every known database Blocked, before and after each test."""
    def reset():
        status, _ = call("POST", "/api/Guard/Mode", {"writable": True})
        assert status == 200
        for db in other_dbs():
            set_db(db, "blocked")
    reset()
    yield
    status, _ = call("POST", "/api/Guard/Panic")
    assert status == 200


@pytest.fixture(scope="module")
def existing_element():
    name = os.environ.get("NEXUS_TEST_ELEMENT")
    if name:
        return name
    status, body = call("POST", "/api/Element/Query", {"type": "SITE", "attributes": ["NAME"], "limit": 1}, cookie=False)
    rows = body.get("Data", {}).get("Rows", []) if status == 200 else []
    if not rows:
        pytest.skip("no existing SITE and NEXUS_TEST_ELEMENT is not set")
    return rows[0]["NAME"]


def test_blocked_dbs_refuse_a_script_that_names_an_existing_element(existing_element):
    status, body = run("CE " + existing_element)
    assert status == 403, (status, body)


def site_exists(name):
    status, body = call("POST", "/api/Element/Query", {"type": "SITE", "attributes": ["NAME"], "limit": 1000}, cookie=False)
    assert status == 200, (status, body)
    return any((r.get("NAME") or "").lstrip("/").upper() == name.upper() for r in body["Data"]["Rows"])


def test_granted_write_lets_a_script_create_a_site_and_work_save_saves_it():
    if site_exists(SITE):
        pytest.fail(f"a SITE named {SITE} already exists: refusing to touch it")
    set_db(TEST_DB, "write")
    created = False
    try:
        status, body = run(f"NEW SITE /{SITE}", [])
        assert status == 200 and body["Data"]["Ok"] is True, (status, body)
        created = site_exists(SITE)
        assert created, "the script reported success but the site is not there"
        status, body = call("POST", "/api/Work/Save", {"db": TEST_DB}, token=False)
        assert status == 200 and body["Data"]["saved"] == TEST_DB, (status, body)
    finally:
        if created:  # only what this run created
            run(f"CE /{SITE}\nDELETE SITE")
            call("POST", "/api/Work/Save", {"db": TEST_DB}, token=False)


def test_work_save_on_a_blocked_db_is_403():
    status, body = call("POST", "/api/Work/Save", {"db": TEST_DB}, token=False)
    assert status == 403, (status, body)


def test_saveWork_inside_a_script_is_403():
    set_db(TEST_DB, "write")
    status, body = run("SAVEWORK")
    assert status == 403, (status, body)


def test_panic_blocks_further_runs():
    set_db(TEST_DB, "write")
    status, _ = call("POST", "/api/Guard/Panic")
    assert status == 200
    status, body = run(f"NEW SITE /{SITE}")
    assert status == 403, (status, body)


@pytest.mark.parametrize("token", [False, True])
def test_guard_set_without_the_panel_cookie_is_401(token):
    status, body = call("POST", "/api/Guard/Set", {"db": TEST_DB, "state": "write"}, cookie=False, token=token)
    assert status == 401, (status, body)
