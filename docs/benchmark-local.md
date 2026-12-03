# Local benchmark: snapshot query batching

A short exploratory comparison on Docker Desktop, with the default Compose profile (one API, one worker, one PostgreSQL, one Redis and one Kafka broker). Both runs used `API_RPS=6 EVENT_RPS=1 HEARTBEAT_RPS=1 DURATION=15s`, one demo tenant and k6 through the API on port 8080. These tests wrote synthetic events to the existing local database.

| Measurement | Before batching | After batching |
| --- | ---: | ---: |
| Completed iterations | 123 | 123 |
| Failed HTTP requests | 0/124 | 0/124 |
| HTTP median | 9.16 ms | 7.49 ms |
| HTTP p95 | 20.53 ms | 49.34 ms |
| Dropped iterations | Not reported | 0 |

The change sends the four snapshot queries as a single PostgreSQL batch, reducing protocol round trips. The two short sequential runs are not controlled: startup effects, accumulated events, workload randomness and other local activity can affect latency. The observed p95 worsened, so these numbers do not demonstrate a speedup or capacity increase. Repeat warm runs against equivalent datasets, separate endpoints in the report and collect resource, database and consumer-lag metrics before drawing performance conclusions. The benchmark measures request acceptance, not end-to-end event processing; use `scripts/load_test.py` for an end-to-end smoke test.
