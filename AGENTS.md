# SIP Testing Tool agent guidance

## Scope and implementation

Before editing, read the request, linked issues, approved decisions, relevant docs, source and tests. Identify changes,
invariants and prohibited outcomes. For substantive or complex work, map criteria to evidence in a concise acceptance matrix.
Resolve material ambiguity before affected work. Follow local conventions for routine decisions. Preserve unrelated user changes.

Use relevant Superpowers skills when available, including `writing-plans` for complex work,
`systematic-debugging` for defects, `test-driven-development` for behavioral changes, `requesting-code-review`
for independent reviews and `verification-before-completion` before claiming success.

Apply skills proportionately to the task. Preserve the approved scope, repository workflow and explicit user
instructions. Avoid unnecessary planning documents, approval checkpoints, implementation agents and repeated
review cycles. Optional tooling must not become a prerequisite for completing the work.

Choose the smallest coherent solution. Preserve unrelated user-visible behavior. Follow [.editorconfig](.editorconfig)
and [code style](README.md#code-style). Always use braces for control flow, even for one statement. Avoid speculative
abstractions, needless infrastructure or compatibility layers and unrelated cleanup. Fix common causes across equivalent
paths. Keep supplementary work independent where its failure could undo or misreport the primary result.

If two consecutive correction cycles expose additional substantive blockers in the same subsystem, reassess design
and ownership before another patch. Identify the recurring cause. Consider simplifying state ownership, removing
redundant state, unifying paths or serializing operations. Rewrite only when evidence warrants it.

## Branches, batches and delivery

- Fetch and start new work at the current remote integration tip (normally `master`). Never implement on it.
  Use short-lived `codex/i<issue-number>-<short-description>` branches with the primary issue number for batches,
  or `codex/<short-description>` without an issue. Continue follow-ups on the existing PR branch without renaming it.
- Combine related criteria and identify shared behavior. Default to one checkout and one PR. Work sequentially
  in requested or dependency order. Use parallel implementation agents or separate implementation worktrees
  only on explicit request. Run focused checks per issue before moving on. Test interactions at checkpoints.
- Self-review the complete diff once, correct substantive defects and verify the combined result after final changes.
  Reserve independent closure audits for separate review requests. Make logical commits, push and open or update
  the PR against the integration branch. Leave it unmerged unless explicitly authorized.

## SIP2, clients and mock server

- Keep shared client serialization, parsing and field interpretation in [sip-core](src/sip-core).
  Preserve [SIP Console](src/sip-console/README.md) JSON configuration, sequencing, exit codes and PRTG XML.
  A failed channel in a completed sequence differs from a fatal transport error.
- Preserve wire compatibility unless a change is approved. Check fixed widths, order, repeats, optional fields,
  separators, padding, encoding, `AY` sequence, `AZ` checksum and termination. Distinguish omitted, empty,
  blank, zero and invalid values. Preserve existing handling of unknown, malformed and incomplete messages.
- Test each direction with representative fixtures and independent expected messages. Round trips can hide shared defects.
- Distinguish standard SIP2, documented vendor rules, observed Polaris behavior and deliberate mock conveniences.
  Scope interpretations by message and profile. Preserve raw values independently of display. Explain units and
  monetary meaning (accrued fines versus posted charges) plainly. Skip implementation, reverse-engineering and vendor build notes.
- Preserve [mock server](src/sip-mock-server/README.md) defaults, options, permissive testing and optional
  strict authentication. Keep Standard and Polaris behavior distinct and their in-memory libraries independent.
  Distinguish per-connection resend state from circulation history that survives reconnects until restart.
- Check successful and rejected operations and resulting state, including any persisted changes. Exercise
  repeats, resends, offline reports, retries and recovery where affected. Control clocks and check timestamps,
  time zones and ordering. Guard against duplicate charges or transactions, revived stale state and unintended writes.
- Automate SIP tests with synthetic loopback fixtures only. Never test against production SIP endpoints. Preserve masking
  in controls and automation, default redaction in both directions and explicit confirmation for unredacted export.
  Keep real credentials, patron data and sensitive transcripts out of commits, fixtures, logs, screenshots and review evidence.

## Avalonia state, interaction and accessibility

Give each mutable value in [the desktop app](src/sip-testing-tool) one owner. Derive command availability,
display and feedback from authoritative state. Avoid competing flags and scattered corrective handlers.
Bind connect, reconnect, send and disconnect to the intended session and endpoint. Propagate cancellation
and distinguish it from failure. Prevent duplicate dispatch and stale callbacks after replacement or teardown.
Match subscriptions and disposal to owner lifetimes. Respect dispatcher affinity and keep UI work bounded.

For log bursts, coalesce expensive work where appropriate without losing messages. Check wrapped appends
and scrolling with active search, expanded details, field inspection, selection, pinned highlights, resizing
and clearing. Keep async updates from stealing focus, selection or the search viewport. Check pending work when search
opens, the model changes or the window closes. Protect responsiveness and existing long-history workloads.

- Exercise [shortcuts](README.md#desktop-keyboard-shortcuts), keyboard activation, Tab and Shift+Tab.
  Keep keyboard focus visible and distinct from selection, caret, hover and highlighting. Check logical focus
  restoration and the next Tab after panels close, controls disappear or content is rebuilt.
- Route commands and Escape to the right interaction among editors, search, inspectors, tooltips and menus.
  Respect modal dialogs and native pickers. Preserve pointer use, hover, text selection, copying and applicable
  non-drag alternatives. Check compact layouts in light and dark themes at minimum size, on resize, with scaling,
  wrapping and long content. Exercise virtualized, recycled and dynamically recreated controls.

Prefer native semantics and established Avalonia mechanisms. Inspect actual automation peers and relationships.
Match names, descriptions, values, roles and states to visible content. Check for duplicate announcements,
internal type names, record strings and model metadata, including after rows are recycled or expanded.
Report headless behavior, peer metadata and events, rendered visual inspection, native platform accessibility
and manual screen-reader results separately. Headless checks cannot establish Narrator, NVDA or Orca speech.
Record platform, reader version and actual speech when tested. See [known limitations](README.md#verification).
Distinguish app defects, proven framework limits and assumptions. Apply WCAG 2.2 with WCAG2ICT guidance.
Check applicability and documented exceptions before citing failures. Avoid overall conformance claims from isolated tests.

## Regression testing and release safety

Follow [verification](README.md#verification) for `src/sip-testing-tool.sln`. Select checks by behavior,
shared dependencies and risk. Preserve sequential isolation for shared dispatcher, console and culture state.

- [tests/sip-tests](tests/sip-tests) covers protocol, field inspection and console contracts.
- [tests/sip-desktop-tests](tests/sip-desktop-tests) covers headless interactions, sessions, settings and updates.
- [tests/sip-mock-server-tests](tests/sip-mock-server-tests) covers loopback exchanges, circulation and CLI integration.

For confirmed defects, capture a failing reproduction before production edits where practical. Use realistic input
and deterministic synchronization. Cover fixes, equivalent paths, passing controls, failures and intermediate state.
Assert prohibited outcomes directly. Update obsolete expectations for approved changes while keeping independent checks.
Check for weaker assertions, poorer fixtures and lost coverage. Investigate flakes and performance failures at source.
Never relax workloads, timeouts or assertions to hide regressions. Separate fresh results, inspected prior evidence, skips
and unavailable checks. Leave unsupported platform, accessibility, performance and packaging claims unverified.

Preserve [PR checks](.github/workflows/desktop-tests.yml) on Windows and Linux, including full suites, repeated focus
and scrolling tests, x64 and ARM64 packages and native ARM64 protocol and update checks. macOS source builds are unsupported.
Check affected [build scripts](build) against [release docs](README.md#github-release-builds) and the [workflow](.github/workflows/release.yml).
Preserve names, layouts, versions, updates, CLI archives and [download links](deployment/cloudflare/README.md).
Keep unsigned PR builds separate from trusted release tags, Windows signing and verified publication. Keep credentials
and signing material out of source and diagnostics. Never alter checks to bypass failures. Require authorization for
release infrastructure changes. Do not sign, publish releases or deploy in routine work.

## Independent review and PR closure audits

“Perform a closure audit of PR N”, “Perform a closure review of PR N” and “Perform a merge-readiness review of PR N”
invoke this full procedure every time, including follow-ups. A PR number suffices. Ask only about decisions material
to the verdict. Stay read-only unless explicitly authorized otherwise. Preserve the user's checkout and unrelated work.
Use temporary worktrees if useful. Keep probes and evidence outside the repo. During read-only audits never implement
fixes, edit files or PRs, commit, push, post GitHub feedback, close issues, merge, sign, release or deploy.

1. Fetch published head and current target. Record both SHAs, integration merge base and actual tested revision,
   including tested merge and relevant tree SHAs where applicable. Read the PR, linked issues, decisions,
   discussion and earlier findings. Build a concise acceptance matrix. Check claims against source and evidence.
2. Inspect every changed file in the full diff from the merge base. Reassess all approved criteria, looking for
   missed defects even in previously reviewed code unchanged since then. Verify each fix, interactions and previously passing behavior.
   Trace shared callers, equivalent paths, ownership and failures. Check test adequacy, fixture fidelity and weakened
   assertions. Probe adverse cases by risk. Compare material findings to the integration baseline for attribution.
   Reproduce when practical. Conclusive source evidence can suffice.
3. Scale review to risk. For substantive audits obtain independent review in a fresh context when available.
   Use available Superpowers review, systematic debugging and verification skills. Reconcile conflicting findings
   with evidence and disclose unavailable review capabilities.

Verify the candidate after its last substantive production change. Preserve required hosted and workflow checks.
Inspect applicable Windows and Linux jobs, architectures, suites and packages. Investigate failures, cancellations,
skips and timeouts. Run missing or invalidated checks and investigate credible new concerns. Reuse evidence
while inputs and assumptions hold. Documentation or unrelated fixture edits alone need no expensive reruns.
Identify required, optional and unavailable manual checks from the contract and affected behavior. Separate
manual accessibility from automation. Neither screen-reader testing nor signing is a universal gate.

### Classify findings and report one verdict

Block substantive contract failures and material introduced or worsened regressions, even if previously missed.
Report nonblocking defects, unrelated pre-existing defects, accepted limitations and optional improvements separately.
Escalate material data integrity, credential exposure, operational safety or release integrity risks for explicit decisions.
For substantive findings give location, expected and actual behavior, evidence, baseline, impact, root cause and smallest credible fix.

Immediately before the verdict recheck remote head and target and reconcile changes. Report identities,
matrix, evidence, independent conclusions, findings and limitations. Rate hosted jobs and each applicable area separately.

| Assessment | Ratings |
| --- | --- |
| Functional approval | GRANTED / WITHHELD |
| Hosted qualification | PASS / FAIL / UNVERIFIED |
| Protocol and integration qualification | PASS / FAIL / NOT REQUIRED / UNVERIFIED |
| Desktop UI qualification | PASS / FAIL / NOT REQUIRED / UNVERIFIED |
| Manual accessibility qualification | PASS / FAIL / NOT REQUIRED / PENDING |
| Packaging qualification | PASS / FAIL / NOT REQUIRED / UNVERIFIED |
| Merge readiness | READY / NOT READY |

Grant functional approval only with evidence the contract holds and no blockers. Rate required checks separately.
Use PASS for verified success, FAIL for failure, UNVERIFIED for missing evidence (PENDING for manual accessibility)
and NOT REQUIRED only when inapplicable. Declare READY and stop only when approval is granted and all required checks pass.
Otherwise report NOT READY. Avoid extra cycles for coverage alone, unrelated defects or unchanged conclusions.

If fixes are needed, give one consolidated Codex task in a single uninterrupted fenced `text` block.
Name the repository and PR, preserve scope, address common causes and specify regression and verification
expectations. Require commit and push on the existing branch without renaming it. Leave the same PR open and unmerged.
