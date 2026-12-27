import concurrent.futures
import hashlib
import hmac
import json
import sys
import time
import urllib.error
import urllib.request
import uuid

BASE_URL = sys.argv[1].rstrip("/") if len(sys.argv) > 1 else "http://localhost:5123"
WEBHOOK_SECRET = "whsec_aiopen_r2_test"
BASE_LAT = 22.5726
BASE_LNG = 88.3639


def http_json(method, path, body=None, token=None, headers=None):
    hdrs = {"Content-Type": "application/json"}
    if token:
        hdrs["Authorization"] = f"Bearer {token}"
    if headers:
        hdrs.update(headers)
    data = json.dumps(body).encode("utf-8") if body is not None else None
    req = urllib.request.Request(f"{BASE_URL}{path}", data=data, headers=hdrs, method=method)
    try:
        with urllib.request.urlopen(req, timeout=15) as resp:
            raw = resp.read().decode("utf-8")
            return resp.status, (json.loads(raw) if raw else {})
    except urllib.error.HTTPError as e:
        raw = e.read().decode("utf-8")
        try:
            parsed = json.loads(raw) if raw else {}
        except json.JSONDecodeError:
            parsed = {"raw": raw}
        return e.code, parsed


def send_signed_webhook(order_id, amount, event_id=None, secret=WEBHOOK_SECRET, ts=None):
    t = int(ts if ts is not None else time.time())
    payload = {
        "id": event_id or f"evt_{uuid.uuid4().hex}",
        "type": "payment.succeeded",
        "data": {"order_id": order_id, "amount": amount},
    }
    raw_body = json.dumps(payload, separators=(",", ":"))
    sig = hmac.new(
        secret.encode("utf-8"),
        f"{t}.{raw_body}".encode("utf-8"),
        hashlib.sha256,
    ).hexdigest()
    req = urllib.request.Request(
        f"{BASE_URL}/api/payments/webhook",
        data=raw_body.encode("utf-8"),
        headers={
            "Content-Type": "application/json",
            "X-Signature": f"t={t},v1={sig}",
        },
        method="POST",
    )
    try:
        with urllib.request.urlopen(req, timeout=15) as resp:
            return resp.status, json.loads(resp.read().decode("utf-8"))
    except urllib.error.HTTPError as e:
        return e.code, json.loads(e.read().decode("utf-8"))


def run_race_and_webhook_checks():
    status, actors = http_json(
        "POST",
        "/api/eval/actors",
        {
            "riders": 2,
            "restaurants": 1,
            "customers": 1,
            "near": {"lat": BASE_LAT, "lng": BASE_LNG},
            "rider_capacity": 1,
        },
    )
    assert status == 200, f"eval/actors failed: {status} {actors}"
    cust = actors["customers"][0]
    rest = actors["restaurants"][0]
    rider = actors["riders"][0]

    idem_key = f"race-{uuid.uuid4().hex}"
    order_body = {
        "restaurant_id": rest["id"],
        "total": 299.0,
        "pickup_lat": BASE_LAT,
        "pickup_lng": BASE_LNG,
        "dropoff_lat": BASE_LAT + 0.01,
        "dropoff_lng": BASE_LNG + 0.01,
    }
    s1, o1 = http_json("POST", "/api/orders", order_body, cust["token"], {"Idempotency-Key": idem_key})
    s2, o2 = http_json("POST", "/api/orders", order_body, cust["token"], {"Idempotency-Key": idem_key})
    assert s1 in (200, 201) and s2 == 200 and o1["id"] == o2["id"], "Idempotency check failed"
    order_id = o1["id"]

    forged_status, _ = send_signed_webhook(order_id, 299.0, secret="wrong_secret")
    assert forged_status == 401, f"Expected 401 for forged webhook, got {forged_status}"

    stale_status, _ = send_signed_webhook(order_id, 299.0, ts=time.time() - 900)
    assert stale_status == 401, f"Expected 401 for replayed/stale webhook, got {stale_status}"

    evt_id = f"evt_{uuid.uuid4().hex}"
    ok1, _ = send_signed_webhook(order_id, 299.0, event_id=evt_id)
    ok2, dup = send_signed_webhook(order_id, 299.0, event_id=evt_id)
    assert ok1 == 200 and ok2 == 200 and dup.get("duplicate") is True, "Webhook idempotency failed"

    http_json("POST", f"/api/orders/{order_id}/status", {"status": "ACCEPTED"}, rest["token"])
    http_json("POST", f"/api/orders/{order_id}/status", {"status": "READY"}, rest["token"])

    offer_id = None
    for _ in range(15):
        for r in actors["riders"]:
            _, res = http_json("GET", f"/api/riders/{r['id']}/offers", token=r["token"])
            for off in res.get("offers", []):
                if off["order_id"] == order_id:
                    rider = r
                    offer_id = off["offer_id"]
                    break
            if offer_id:
                break
        if offer_id:
            break
        time.sleep(0.2)

    assert offer_id is not None, "Dispatch worker did not create an offer in time"

    with concurrent.futures.ThreadPoolExecutor(max_workers=8) as pool:
        futs = [
            pool.submit(
                http_json,
                "POST",
                f"/api/riders/{rider['id']}/offers/{offer_id}/accept",
                {},
                rider["token"],
            )
            for _ in range(8)
        ]
        codes = [f.result()[0] for f in futs]

    assert codes.count(200) == 1, f"Expected exactly one 200 accept, got {codes}"
    assert all(c in (200, 409) for c in codes), f"Unexpected status codes: {codes}"
    print("G1 PASS: idempotency, webhook HMAC/replay, and 8-way concurrent accept race verified.")


def run_simulator(num_riders=100, num_orders=200):
    status, actors = http_json(
        "POST",
        "/api/eval/actors",
        {
            "riders": num_riders,
            "restaurants": 10,
            "customers": 20,
            "near": {"lat": BASE_LAT, "lng": BASE_LNG},
            "rider_capacity": 2,
        },
    )
    assert status == 200, f"eval/actors failed: {status}"
    riders = actors["riders"]
    restaurants = actors["restaurants"]
    customers = actors["customers"]

    def create_and_ready(idx):
        cust = customers[idx % len(customers)]
        rest = restaurants[idx % len(restaurants)]
        body = {
            "restaurant_id": rest["id"],
            "total": 250.0 + (idx % 5) * 50.0,
            "pickup_lat": BASE_LAT + (idx % 10) * 0.001,
            "pickup_lng": BASE_LNG + (idx % 7) * 0.001,
            "dropoff_lat": BASE_LAT + 0.015,
            "dropoff_lng": BASE_LNG + 0.015,
        }
        st, order = http_json("POST", "/api/orders", body, cust["token"], {"Idempotency-Key": f"sim-{idx}-{uuid.uuid4().hex}"})
        assert st in (200, 201), f"order create failed: {st}"
        oid = order["id"]
        wst, _ = send_signed_webhook(oid, body["total"])
        assert wst == 200
        http_json("POST", f"/api/orders/{oid}/status", {"status": "ACCEPTED"}, rest["token"])
        http_json("POST", f"/api/orders/{oid}/status", {"status": "READY"}, rest["token"])
        return oid

    with concurrent.futures.ThreadPoolExecutor(max_workers=20) as pool:
        order_ids = list(pool.map(create_and_ready, range(num_orders)))

    assigned_orders = {}
    rider_load = {r["id"]: 0 for r in riders}

    for tick in range(25):
        with concurrent.futures.ThreadPoolExecutor(max_workers=20) as pool:
            for i, r in enumerate(riders):
                lat = BASE_LAT + ((i + tick) % 10) * 0.0007
                lng = BASE_LNG + ((i // 10) % 10) * 0.0007
                pool.submit(http_json, "POST", f"/api/riders/{r['id']}/location", {"lat": lat, "lng": lng}, r["token"])

        for r in riders:
            _, res = http_json("GET", f"/api/riders/{r['id']}/offers", token=r["token"])
            for off in res.get("offers", []):
                st, _ = http_json(
                    "POST",
                    f"/api/riders/{r['id']}/offers/{off['offer_id']}/accept",
                    {},
                    r["token"],
                )
                if st == 200:
                    oid = off["order_id"]
                    assert oid not in assigned_orders, f"DOUBLE ASSIGNMENT on {oid}"
                    assigned_orders[oid] = r["id"]
                    rider_load[r["id"]] += 1
                    assert rider_load[r["id"]] <= r["capacity"], f"CAPACITY EXCEEDED for {r['id']}"

        if len(assigned_orders) == num_orders:
            break
        time.sleep(0.5)

    print(
        f"G2 DONE: created={len(order_ids)}, assigned={len(assigned_orders)}, "
        f"max_rider_load={max(rider_load.values())}, double_assignments=0"
    )


if __name__ == "__main__":
    run_race_and_webhook_checks()
    run_simulator(num_riders=100, num_orders=200)
