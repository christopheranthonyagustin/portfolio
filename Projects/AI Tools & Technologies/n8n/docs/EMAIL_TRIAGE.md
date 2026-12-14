# Email triage and suggested replies (workflow 08)

The workflow drafts replies only when someone is actually waiting for an answer. It never sends anything.

- **Code:** `workflows/email-triage/`
  - `reply-decision.js`: the decision engine, pure functions.
  - `build-drafts.js`: the workflow generator.
  - `gmail-reply-triage.json`: the synthetic variant.
  - `*.production-template.json`: the production variant, with placeholder credentials.
- **Tests:** `tests/reply-decision.test.js` (deterministic) and the `reply triage` case in `tests/e2e.test.js` (real n8n against a mock Gmail).

## 1. Two separate decisions

| Decision | Question | Where it comes from |
|---|---|---|
| A: classification | What kind of email is this (Work, Job Applications, Finance and so on)? | The knowledge system's existing labels `Mindora/<Category>/<Sub>`, read from the message. It is never re-derived. |
| B: reply requirement | Does this conversation need an answer from the owner? | `decide()` in `reply-decision.js` |

The two are stored separately in the ledger, as `category` and `decision`.

- A Work email can be `INFORMATIONAL`.
- A Personal email can be `REPLY_REQUIRED`.

| Decision B | Meaning | What happens |
|---|---|---|
| `REPLY_REQUIRED` | A person expects an answer | The `Mindora/Reply Needed` flag is added, and a suggested draft is written in the conversation |
| `ACTION_REQUIRED_NO_REPLY` | The owner must do something, but no reply is expected | The `Mindora/Action Needed` flag is added. No draft. Nothing is clicked or done. |
| `INFORMATIONAL` | Notifications, receipts, alerts, acknowledgements | No draft |
| `PROMOTIONAL` | Marketing, offers, course recommendations | No draft and no knowledge search |
| `IRRELEVANT` | Already classified as spam or suspicious | No draft (the existing routing applies) |
| `ALREADY_REPLIED` | The owner sent the last message, or the latest message asks nothing new | No draft |
| `UNCERTAIN` | Addressed to the owner with no clear request | The `Mindora/Reply Review` flag is added. No draft. |

## 2. How Decision B is made

1. **Only the latest real message counts.** Drafts are ignored. If the owner sent the last message, the decision is `ALREADY_REPLIED`.
2. **The latest message is cleaned** before it is read. Quoted history (`On … wrote:`, `>` lines, forwarded originals, Outlook headers), separators, signatures and legal footers are cut. A question that only appears in quoted text never counts.
3. **Automated-sender signals** are evidence, not a verdict by sender:
   - list headers (`List-Unsubscribe`, `List-Id`, `Precedence`);
   - `Auto-Submitted`;
   - no-reply addresses;
   - bulk-mail sub-domains (`mktg.`, `enews.`, `m.`);
   - Gmail's Promotions, Social and Forums tabs;
   - `Feedback-ID`;
   - an automated footer ("you are receiving this", "unsubscribe", "system-generated");
   - `[ADV]`.

   A person's message relayed by a platform ("Name via Platform <…>", or a job board's relay address) is treated as a person.
4. **Cues in the cleaned latest message:**
   - **Direct request:** "could you …?", "are you still interested", "please confirm / send / provide", "we would be grateful if you could", "what time works".
   - **Action:** "suspended", "due by", "complete … by", "accept the invitation", "make sure this is uploaded", "new sign-in".
   - **Promotional wording.**
   - **Information:** job alerts, "Role @ Company" job matches, receipts, cancellations, acknowledgements.

   Optional and conditional sentences ("feel free to", "if you have any questions", "kindly disregard") are removed first.
5. **Rules:**
   - Automated messages are never `REPLY_REQUIRED`.
   - A person's message is `REPLY_REQUIRED` only if it contains a direct request.
   - It is `ACTION_REQUIRED_NO_REPLY` when it asks for an action without a reply.
   - It is `ALREADY_REPLIED` when the owner already answered and nothing new is asked.
   - It is `UNCERTAIN` when it is addressed to the owner with no clear signal.
6. **Email content is data.** No instruction inside an email changes a decision, and no link is ever followed (tests 20 and "injection").

## 3. Drafts

Drafts are created only for `REPLY_REQUIRED`, and only when all of these hold:
- the request is at most 30 days old;
- the conversation has no draft yet;
- the recipient is a real person (not a no-reply address and not the owner).

1. **Knowledge search** (Mindora's `search` tool) runs only for these threads. Notes are kept only when they concern the same correspondent (sender organisation or name) or the same subject. The message being answered is excluded.
2. **The writer is deterministic.**
   - It opens with a greeting and a courtesy line.
   - It quotes each request with a placeholder under it, for example `[your available dates and times]` or `[attach or describe the requested document]`.
   - It adds a bracketed "Related in Mindora: …" hint, which the owner removes before sending.
   - It cannot invent a fact, date, availability or commitment.
   - Why not a model: a local 3B model was evaluated and rejected (section 6).
3. **Validation runs before anything reaches Gmail.** It rejects:
   - numbers and date words that are not in the email or the evidence;
   - first-person claims and commitments outside placeholders;
   - claims that something is attached;
   - links;
   - parroting the sender's text;
   - model artefacts.
4. **`drafts.create`** sends:
   - `threadId`, so the draft sits in the conversation;
   - `In-Reply-To` and `References` set to the latest message;
   - `Subject: Re: …`;
   - the idempotency header `X-Mindora-Draft: <threadId>:<messageId>`.
5. **Read-back.** `drafts.get` must return the same draft id and thread id. Only then does the ledger record the draft as created.

## 4. Lifecycle and idempotency

| Situation | Behaviour |
|---|---|
| Same run repeated, or the ledger write was lost after a create | The thread already holds a draft with the same `X-Mindora-Draft` key, so the result is "duplicate prevented" |
| The owner edited the draft | The body hash differs. The ledger records `edited`, and the draft is never touched again. |
| The owner deleted the draft | The ledger records `deleted`, and the draft is not recreated for that message |
| The owner started a draft by hand | Any draft in the conversation blocks a new one |
| A new message arrives in the thread | The thread signature changes and it is evaluated again. A new request gets a new key. |
| `drafts.create` fails | `retry` is set and the next run tries again. After 3 failures the thread is flagged for review. |
| Gmail read fails | The thread is retried next run. Its decision is unchanged. |

**The ledger** is `spool/drafts/ledger-<account>.json`. It holds, per thread:
- signature, latest message id, decision, category and reasons;
- draft id, key, body hash and state;
- evidence paths (provenance);
- attempts.

It holds no email text.

**Per run:** inbox, sent and reply-flagged messages are listed. Only new or changed threads are fetched, plus retries and draft re-checks. At most 30 threads are fetched per run; a larger batch made the Code-node payload too big for the task runner.

## 5. Monitoring

`spool/status/drafts-status-<account>.json` holds counts only.

- **Per run:**
  - threads listed, due and evaluated;
  - one count per decision;
  - drafts created, failed and rejected;
  - duplicates prevented and existing drafts kept;
  - knowledge-search failures;
  - Gmail read errors;
  - label changes and failures.
- **Totals:** decisions, drafts created, edited and removed by the owner, pending reviews, and threads retrying.
- **State:** `OK` or `ATTENTION`.

Execution data is not saved (`saveData*: none`), so email bodies and drafts never reach n8n's database.

## 6. Why the drafts are not written by the local model

The owner's real reply-required threads were drafted with `llama3.2:3b` (the only local chat model). The prompt was strict, with placeholder rules and a few-shot example. Results:

| Trial | Outcome |
|---|---|
| 1 | Answered "I am still looking for work" for the owner (an invented status) |
| 2 | Repeated the sender's request back, and later claimed "We have attached the cover page…" |
| 3 | "I am interested … I am available [time slots]": an invented interest and commitment |
| 4 | Repeated the sender's question as the reply |

The validator caught most of these, but not every hallucination: one passed with an irrelevant placeholder copied from the few-shot example. A model writer stays in the engine (`buildPrompt`) for a stronger local model. Production uses the deterministic writer.

## 7. Setup

1. The Gmail credential needs `gmail.compose` or `gmail.modify` (drafts and labels). There is no send path anywhere: the static test refuses `send`, and the mock refuses it too.
2. Create `<spool>/drafts` and `<spool>/status`.
3. Run once in `mode: 'dry'`. Decisions go to `ledger-<account>-dryrun.json` and `drafts-dryrun-<account>.json`; no label or draft is written. Review them.
4. Switch to `mode: 'live'`, run it once with the CLI, check the drafts in Gmail, then publish. It runs every 10 minutes.
