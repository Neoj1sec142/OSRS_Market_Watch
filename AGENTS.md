# OSRS Market Watch engineering policy

## Human Git ownership

The human exclusively owns Git history. This applies to the lead, every subagent, and every future session. Use Git only for read-only inspection such as `git status --short`, `git diff`, `git log`, `git show`, and `git ls-files`.

Never run `git add`, `git commit`, `git push`, `git merge`, `git rebase`, `git tag`, `git reset`, `git cherry-pick`, `git stash`, `git switch`, or `git checkout`. Never change branches, Git history, or the index through another tool. Never automatically publish or deploy. Edit application source only when explicitly authorized by a development task and leave all changes unstaged for human review.

## Production and SQLite

Production collection runs on a headless macOS ARM64 MacBook. The production database has been recovered from corruption and collection is functioning. Do not connect to, modify, restart, deploy to, or otherwise interact with production without explicit human authorization.

Use disposable SQLite databases for tests. Never use live production data as a writable fixture. Preserve historical market observations, keep destructive retention disabled, and leave historical incomplete batches alone unless the human explicitly approves changes. Prioritize SQLite integrity, WAL behavior, transaction boundaries, and preservation of historical data.

## Delegation and verification

- Use one agent for small or straightforward tasks. Delegate only bounded, independently useful work. Allow at most two concurrent subagents and have only the lead delegate.
- Use lightweight models for exploration and test inspection. Reserve stronger models and higher reasoning effort for work that merits them, including architecture, concurrency, data integrity, and difficult debugging. Verify model availability before delegation and disclose any proposed substitution.
- Give subagents a narrow question and relevant paths. Avoid forwarding full files or conversation history when a short brief suffices. Use targeted searches, reuse findings, and require concise evidence with paths and line references.
- The explorer traces relevant code. The test scout finds tests, plans focused verification, and diagnoses provided failures. The reviewer checks correctness, security, transactions, concurrency, and regressions. These roles are read-only.
- Subagents inherit the parent session's permissions. Use a read-only parent session when filesystem enforcement is required.
- The lead owns architecture, cross-component integration, complex edits, conflict resolution, and final verification. Coordinate test runs so agents do not duplicate builds or tests. Close completed threads when possible. Claim token savings only when delegation demonstrably avoided needless work.
- If native delegation or the assigned models are unavailable, use one lead agent to perform the same focused exploration, verification planning, and review in sequence. Report the limitation.

Bootstrap authorizes workflow configuration only. Wait for explicit human approval before starting ingestion resilience work.
