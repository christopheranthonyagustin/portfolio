# Email triage and reply decision assessment (workflow 08)

Date: 2026-12-14/15. Scope: the owner's production remediation brief for Mindora's Gmail reply assistance (workflow 08,
drafts only, never sent). Design: [docs/EMAIL_TRIAGE.md](../docs/EMAIL_TRIAGE.md).

## Status

| Part | Status |
|---|---|
| Reply decision separate from classification (7 outcomes) | Implemented and tested; **production active** |
| Flag labels (`Reply Needed` corrected; `Action Needed` added) | **Production active**, verified in the mailbox |
| Suggested drafts in the conversation, read back from Gmail | **Production active**: 4 drafts, all verified |
| Idempotency, manual edits, deletions, API failure | Tested (unit and end-to-end). In production: duplicate prevention seen on every re-run. Edits and deletions have not happened yet. |
| `UNCERTAIN` review flag (`Reply Review`) | Implemented and tested. No production case yet, so the label does not exist yet. |
| Local-model draft writer | Evaluated on real threads and **not used** (section 4) |

## 1. Root cause of the empty Drafts folder

1. **No draft action was ever created.**
   - Workflow 08 claims `kind=draft` actions from Mindora (`GET /v1/email/actions?kind=draft`).
   - Mindora's email processor only records `draft_status = planned` ("phase 5"); it never enqueues a draft action.
   - Mindora's `email_actions` table held 690 label actions and 0 draft actions.
   - So workflow 08 ran every 5 minutes and always found nothing.
2. **The reply flag behind it was unreliable.**
   - Mindora's rule sets `reply_required` when any line of the subject or full body (quoted text included) ends with "?", or matches phrases like "can you".
   - Mailing lists are excluded only when they are filed as Reference or Spam.
   - 124 messages carried `Mindora/Reply Needed`, 65 of them in Job Applications (mostly job-board alerts).
   - Drafting from that flag would have produced mostly useless drafts.

## 2. What changed

- **Workflow 08** was rebuilt in place, with the same id and name prefix. The old definition is backed up locally.
- **New flow:**
  1. List recent inbox, sent and reply-flagged messages.
  2. Fetch whole conversations that changed.
  3. Make Decision B.
  4. Update the flag labels.
  5. For `REPLY_REQUIRED` only: knowledge search, deterministic draft, validation, `drafts.create`, read-back.
  6. Write the ledger and the status file.
- **Mindora's code and databases are unchanged.** Decision A is read from Mindora's labels. Mindora's own `reply_required` column still uses the old rule (see the limitations section).
- **Labels:**
  - `Mindora/Reply Needed` now follows Decision B. It was removed from messages that do not need a reply, and stays on 7 messages in 4 threads.
  - `Mindora/Action Needed` is new: 7 messages.
  - `Mindora/Reply Review` is created on first use.

  These are flags under the existing prefix, like `Reply Needed` and `Security Review`. No category was added. The
  owner's Work and Personal labels, workflow 07 and its mirror are untouched. INBOX is never removed.

## 3. Production verification

| Measure | Value |
|---|---|
| Dry run, no writes (last 30 days, inbox and sent) | 166 threads. Reviewed by hand, and 2 wrong calls were fixed before going live: a badge notification taken as needing a reply, and a password notice marked uncertain. |
| Live triage (including older reply-flagged threads) | 181 threads |
| Results by decision | 4 reply required, 7 action required, 57 informational, 82 promotional, 10 irrelevant (already classified suspicious), 21 already replied, 0 uncertain |
| Drafts created | 4, each read back from Gmail with the same draft id and thread id, and the idempotency header kept |
| The 4 conversations | 2 HR interview scheduling requests, a recruiter asking whether the owner is still looking, and a liquidator asking for a bank document |
| Re-runs | 4 of 4 "duplicate prevented" on each later run; 0 new drafts; 0 label changes |
| Drafts in Gmail (`in:drafts`) | 4 |
| Sent mail since the work began | 1, the owner's own message from before the work started. Nothing was sent by the workflow. |
| Deleted or archived | none |
| Errors | One run hit 13 Gmail read errors (quota). Those threads were retried and finished the next run. 0 draft failures, 0 label failures, 0 search failures. |
| Schedule | Published; runs every 10 minutes |

**Spot check of the owner's examples:**
- Job-board alerts and matches, including those in the Promotions tab: `INFORMATIONAL`.
- The job-board recruiter's own question: `REPLY_REQUIRED`.
- Course platform and bank offers, rewards giveaways: `PROMOTIONAL`.
- App store policy notice and receipt: `INFORMATIONAL`. Its "subscription suspended due to payment issue" message: `ACTION_REQUIRED_NO_REPLY`.
- Government office acknowledgement: `INFORMATIONAL`. The owner's own inquiry, with no answer yet: `ALREADY_REPLIED`.
- Liquidation correspondence asking for a document: `REPLY_REQUIRED`.
- The background-check "confirming receipt" message: `ALREADY_REPLIED`.
- An employer's "please make sure this is uploaded": `ACTION_REQUIRED_NO_REPLY`.

## 4. The local model was not good enough to write drafts

`llama3.2:3b`, the only local chat model, drafted the 4 real conversations under strict rules.
- **3 of 4 were rejected by the validator.** The faults: invented interest and availability, a claim that a document was attached, and the request parroted back.
- **The 4th passed** but carried an irrelevant placeholder copied from the prompt's example.

The production writer is therefore deterministic. It quotes each request with a placeholder, so it cannot invent anything. Mindora's related notes are cited in a bracketed hint. The model path remains in the engine for a stronger local model; it is not used.

## 5. Tests

| Suite | Result |
|---|---|
| `tests/reply-decision.test.js`: the brief's 20 scenarios, plus MIME threading, stale and no-reply, independence of A and B, prompt injection | **24 of 24 pass** |
| End-to-end `reply triage` (real n8n CLI, mock Gmail with whole conversations, mock knowledge search) | **pass**. It covers: one draft, in the conversation, with `In-Reply-To`; the relevant note cited; search called once; the owner's own draft kept; a wrong flag removed; the action flag created; nothing archived; a re-run makes no duplicate; an edited draft is untouched; a deleted draft is not recreated; a 500 on create gives retry and then success; nothing sent. |
| Static suite (no send, delete, trash or INBOX removal anywhere; no personal addresses) | pass |

## 6. Acceptance criteria

| Criterion | Evidence |
|---|---|
| Classification and reply decisions are separate | ledger `category` vs `decision`; extra test "independent" |
| The sender alone does not decide | tests 1 and 2 (same job board: alert vs recruiter); real job-board, government and bank threads |
| Conversation context is evaluated | `ALREADY_REPLIED` from the thread (21 in production); tests 12 and 19 |
| Automated and promotional mail get no drafts | 139 informational or promotional threads in production, 0 drafts; tests 1 and 4 to 7 |
| Business correspondence gets drafts | 4 production drafts; tests 2, 3, 8, 10 and 11 |
| Answered conversations get no duplicates | test 12; production `ALREADY_REPLIED` |
| Action vs reply is distinguished | 7 `ACTION_REQUIRED_NO_REPLY` in production; tests 13 and 20 |
| Uncertain cases are surfaced | test 14 (`Reply Review` flag); none in production yet |
| Knowledge search is selective | called only for drafts (4 calls in production; 1 in e2e) |
| Drafts are physically in Gmail and in the right conversation | read-back plus `in:drafts` = 4, each inside its thread with the right recipient |
| Manual edits are preserved; retries are idempotent | tests 16 to 18, e2e; production re-runs |
| Nothing sent or deleted | no send path; mock refuses; production Sent check |

## 7. Limitations

1. **Mindora's own `reply_required` column is still the old rule.** n8n's decision governs the Gmail flags and drafts. Porting `reply-decision.js` into Mindora's C# rules, so its UI agrees, is a recommended follow-up. It was not done here because Mindora's code was out of scope.
2. **The rules are lexical.** Unusual phrasings can be missed. Nothing is drafted for `UNCERTAIN`; it is flagged for review instead.
3. **Drafts are scaffolds.** The owner writes the substance into the placeholders. That is deliberate, given the model findings above.
4. **Gmail quota.** At most 30 threads are fetched per run. A burst can trip the per-user quota; the affected threads are retried on the next run.
5. **Not yet seen in production:** `UNCERTAIN`, edited drafts and deleted drafts. They are tested only with the mock.
