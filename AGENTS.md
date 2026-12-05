# HomeSentinel: guidance for coding agents

- Read the README and relevant code and documentation before making changes; verify context against the code. Knowledge graphs are derived aids: check their analyzed commit against `git rev-parse HEAD` and treat missing or different revisions as stale; never substitute a graph for inspecting the relevant code.
- Follow Understand → Design → Execute → Verify. See [docs/engineering-workflow.md](docs/engineering-workflow.md) for the system map and checks.
- Define the goal, scope, and acceptance criteria; explain important architectural trade-offs. Prefer simple solutions and preserve behavior outside the requested scope.
- Add meaningful tests for features or fixes where the risk warrants them; when practical, write a reproducing test before fixing a bug. Review the diff for effects on existing flows, run appropriate checks, and report what could not be run.
- Review correctness, error handling, concurrency, security, and performance as relevant to the change. Investigate root causes when fixing bugs.
- Base performance and scalability claims on measurements; never invent test or benchmark results. Analyze complexity where useful.
- Do not read, print, or commit secrets unnecessarily. Avoid real camera data; preserve tenant isolation and existing trust boundaries.
- Check the impact of state-changing tests: some stop containers or write data. Do not delete user data or volumes unless requested.
- Update relevant documentation; report results, limitations, and remaining risks. Do not describe proposals as implemented features.
