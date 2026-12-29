"""In-memory concurrency checks. Does not call the live HomeSentinel stack."""
import json
import platform
import time


def claim(attempts, job_id, owned):
    attempts[job_id] = attempts.get(job_id, 0) + 1
    owned[job_id] = attempts[job_id]
    return attempts[job_id]


def finish(attempts, job_id, claimed):
    if attempts.get(job_id) != claimed:
        return False
    del attempts[job_id]
    return True


def next_seq(rows):
    for seq, camera, locked in sorted(rows):
        if locked:
            continue
        if any(earlier_camera == camera and earlier_seq < seq for earlier_seq, earlier_camera, _ in rows):
            continue
        return seq
    return None


def main():
    started = time.perf_counter()
    attempts = {}
    owned = {}
    first = claim(attempts, 7, owned)
    second = claim(attempts, 7, owned)
    stale = finish(attempts, 7, first)
    fresh = finish(attempts, 7, second)
    rows = [(1, "front", True), (2, "front", False), (3, "gate", False)]
    report = {
        "live_stack": False,
        "cameras_measured": 0,
        "machine": platform.platform(),
        "python": platform.python_version(),
        "stale_finish_removed_job": stale,
        "fresh_finish_removed_job": fresh,
        "other_camera_seq_while_front_locked": next_seq(rows),
        "elapsed_ms": round((time.perf_counter() - started) * 1000, 3),
        "note": "Simulation only. API latency, Kafka lag, and camera capacity were not measured.",
    }
    print(json.dumps(report, indent=2))
    if stale or not fresh or report["other_camera_seq_while_front_locked"] != 3:
        raise SystemExit(1)


if __name__ == "__main__":
    main()
