# Concurrency tests

Unit tests in `tests/HomeSentinel.Tests/ConcurrencyTests.cs` do not need PostgreSQL, Redis, or Kafka. They cover:

- a full CPU gate and release after an exception
- an SMTP gate that rejects before the send starts
- cancellation while waiting for a slot
- configuration bounds
- stale Web Push completion
- SQL ownership predicates
- offline scan spacing
- gateway claim order across cameras
- the Kafka partition key
- enrichment lease fencing and the claim SQL
- mail state rules: sent only after SMTP acceptance, unknown is not retried

Lite uses a temporary SQLite file under the temp directory, never `homesentinel.db`. `LiteConcurrencyTests` writes eight alerts at once and checks login still rejects an unknown user and a wrong password.

Browser coverage is `node tests/guard_delivery_regression_test.js`. Scenarios 1–24 are the previous delivery regressions. Scenarios 25–27 check an in-flight sample, a detector callback after disarm, and repeated detector failures.

Integration tests marked `DependencyFact` stay skipped unless `TEST_DATABASE_URL` and `TEST_REDIS_URL` point at an isolated stack. Do not point them at the Compose project that is already serving the demo. `gateway_integration.py` and `quota_integration.py` stop containers. They were not run.

Android and Mac were not built on this Windows machine. Treat those paths as NOT TESTED.
