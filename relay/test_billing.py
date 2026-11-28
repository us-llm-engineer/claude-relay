"""Billing date of each account: the next monthly anniversary of the subscription start (an estimate), cached, never logging the token."""
import datetime as dt, io, json, os, sys
sys.path.insert(0, os.path.dirname(__file__))
import usage

U = dt.timezone.utc
def at(y, m, d): return dt.datetime(y, m, d, 12, tzinfo=U)

def test_next_billing_is_the_following_month_when_the_day_has_passed():
    assert usage.next_billing("2026-09-17T17:12:24.987110Z", at(2026, 11, 13)) == "2026-11-17"
    assert usage.next_billing("2026-09-17T17:12:24Z", at(2026, 11, 18)) == "2026-12-17"

def test_boundaries_today_is_not_next_and_year_rolls_over():
    assert usage.next_billing("2026-09-17T00:00:00Z", at(2026, 11, 17)) == "2026-12-17"      # billed today: the next one is a month on
    assert usage.next_billing("2026-09-17T00:00:00Z", at(2026, 12, 18)) == "2027-01-17"

def test_day_31_is_clamped_to_the_month_end():
    assert usage.next_billing("2026-01-31T10:00:00Z", at(2026, 2, 1)) == "2026-02-28"
    assert usage.next_billing("2026-01-31T10:00:00Z", at(2028, 2, 1)) == "2028-02-29"

def test_a_start_in_the_future_gives_the_start_month_anniversary_after_it():
    assert usage.next_billing("2026-12-05T00:00:00Z", at(2026, 11, 13)) == "2027-01-05"

def test_garbage_start_gives_none():
    assert usage.next_billing(None) is None and usage.next_billing("not a date") is None

PROFILE = {"organization": {"organization_type": "claude_pro", "billing_type": "stripe_subscription", "subscription_status": "active", "subscription_created_at": "2026-09-17T17:12:24Z"}, "account": {"email": "x@y.z"}}

def test_billing_from_profile_keeps_no_identity_and_says_it_is_an_estimate():
    b = usage.billing_from_profile(PROFILE, at(2026, 11, 13))
    assert b == {"plan": "claude_pro", "status": "active", "billing_type": "stripe_subscription", "since": "2026-09-17", "next": "2026-11-17", "basis": "monthly anniversary of the subscription start (estimate)"}
    assert "x@y.z" not in json.dumps(b)
    assert usage.billing_from_profile({}, at(2026, 11, 13)) is None

class Resp(io.BytesIO):
    def __enter__(self): return self
    def __exit__(self, *a): pass

def test_billing_for_caches_six_hours_retries_a_failure_after_half_an_hour_and_keeps_the_last_good_date():
    usage._BILL.clear(); calls = []; clock = [1000.0]
    def ok(req, timeout=0): calls.append(req.full_url); return Resp(json.dumps(PROFILE).encode())
    def bad(req, timeout=0): calls.append("bad"); raise OSError("down")
    first = usage.billing_for("a@x", "TOKEN", at(2026, 11, 13), opener=ok, clock=lambda: clock[0])
    assert first["next"] == "2026-11-17"
    clock[0] += 3600; usage.billing_for("a@x", "TOKEN", at(2026, 11, 13), opener=bad, clock=lambda: clock[0]); assert len(calls) == 1   # cached
    clock[0] += 6 * 3600; again = usage.billing_for("a@x", "TOKEN", at(2026, 11, 13), opener=bad, clock=lambda: clock[0])
    assert calls[-1] == "bad" and again == first                                                                                         # failed refresh: last good date stays
    n = len(calls); clock[0] += 60; usage.billing_for("a@x", "TOKEN", at(2026, 11, 13), opener=bad, clock=lambda: clock[0]); assert len(calls) == n   # failure not hammered
    usage._BILL.clear(); assert usage.billing_for("b@x", "T", at(2026, 11, 13), opener=bad, clock=lambda: 5.0) is None

def test_the_token_is_sent_only_in_the_header():
    usage._BILL.clear(); seen = {}
    def ok(req, timeout=0): seen.update(url=req.full_url, auth=req.get_header("Authorization")); return Resp(json.dumps(PROFILE).encode())
    usage.billing_for("c@x", "SECRETTOKEN", at(2026, 11, 13), opener=ok, clock=lambda: 1.0)
    assert "SECRETTOKEN" not in seen["url"] and seen["auth"] == "Bearer SECRETTOKEN"
