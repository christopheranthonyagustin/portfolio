# Email label and folder routing

The routing pattern, the production failure it fixed, and how to verify real mailbox state.

## 1. Pattern

```mermaid
sequenceDiagram
  participant P as Gmail / Outlook
  participant M as Monitor workflow (n8n)
  participant S as Shared pipeline (n8n)
  participant K as Knowledge system (decides)
  participant L as Label workflow (n8n)
  M->>P: list messages since checkpoint - overlap
  M->>S: execute (batch)
  S->>S: write spool file (pending)
  S->>K: POST messages (idempotent by provider+account+id)
  K-->>S: accepted / duplicate
  S->>S: write delivered marker
  K->>K: screen, classify, create label action
  L->>K: claim actions (lease 10 min)
  L->>P: list labels, create missing (parents first)
  L->>P: modify message: addLabelIds
  L->>L: verify every intended label id is on the message
  L->>K: report ok / failure (failure is retried, then dead-lettered)
```

**The application decides; n8n applies.** The label names come from the classification, for example `Mindora/<Category>/<Subcategory>`, plus `Mindora/Reply Needed` and `Mindora/Security Review`. The workflow never invents a category.

## 2. The production failure this project fixed (case study)

| Step of the chain | Evidence | Verdict |
|---|---|---|
| Discovery, normalization, delivery | 636 messages imported, 0 rejected, monitor runs every 5 minutes | Working |
| Classification | 664 messages classified, among them 16 as Work | Working |
| Destination mapping | 664 label actions queued, e.g. `Mindora/Work/Project Updates` | Working |
| **Label application** | The label workflow had **0 executions ever**: it was imported but never activated. 664 actions were pending. The Gmail account had no `Mindora/*` label at all. | **Root cause** |
| Latent defect, found while fixing | When a label could not be resolved to an id, the workflow sent an empty label list and reported the action as **done**. The message would have been marked complete with no label. | Fixed: strict gate and verification |
| Why `label:work` stayed empty | `Work`, `Personal` and `Receipts` are the owner's own top-level labels (created before this system). The routing scheme writes nested `Mindora/...` labels. `label:work` never matches `Mindora/Work/...`. | Explained. A mirror into existing same-name labels was added. |
| Archive behaviour | The scheme sends `remove: []` and `markRead: false`: nothing is archived. | Correct, unchanged |

### Fix

1. **Strict resolution.** An action whose labels do not all resolve to ids goes to a failure report. Failures are retried with backoff and dead-lettered after 8 attempts.
2. **Verification.** After `messages.modify`, every intended label id must be present in the returned label list, or the action is reported as failed. A separate read-only verification workflow re-reads messages and label counts independently.
3. **Parent labels first.** `Mindora`, then `Mindora/Work`, then `Mindora/Work/Project Updates`, so Gmail nests them.
4. **Mirror (configurable).** When the category equals an existing top-level label of the owner (`Work`, `Personal`), that label is added too. The workflow never creates or removes it, and `MIRROR = []` turns this off.
5. **Activation.** Import as inactive, run one controlled batch, verify in the mailbox, publish, restart, then let the 2-minute schedule drain the queue in batches of 20.

## 3. Gmail facts that matter

- Labels belong to messages. A conversation appears under a label if any of its messages has it.
- Adding a label does not remove `INBOX`. Archiving means removing `INBOX`, and only an explicit rule may do it, after the destination label is verified.
- A parent label's view does not include its children's messages.
- Search syntax: nested labels use dashes (`label:mindora-work-project-updates`). Spaces and slashes become `-`.
- `messages.modify` is idempotent: adding a label twice leaves one label.

## 4. Outlook

Outlook has folders and categories. The existing routing scheme asks for **categories only**: it merges the existing categories with `Mindora - <Category> - <Subcategory>` and never overwrites them. Moving to a folder changes the message id and would need its own explicit rule. It was not invented here. **Status: DEFERRED.** The owner has no company mailbox yet. The Outlook workflows are kept unchanged and inactive, and they already carry the checkpoint guard. Enabling them later needs only three steps, with no change to the shared pipeline (WF-06), which is provider-neutral:
1. sign in a Microsoft Outlook OAuth2 credential in n8n;
2. enable the Mindora `outlook-work` account;
3. run one controlled batch, verify the categories on the messages, then publish 04, 05 and 07 Outlook.

## 5. Verifying real mailbox state

Do not trust a successful execution. Check the mailbox itself with read-only calls that return no content:

- `GET users/me/labels/{id}?fields=id,name,type,messagesTotal,threadsTotal`
- `GET users/me/messages/{id}?format=minimal&fields=id,threadId,labelIds`
- `GET users/me/messages?q=label:work&fields=messages/id,resultSizeEstimate`

The portfolio workflow `email-routing/gmail-label-routing.json` reads back every message after modifying it. The tests assert the mock mailbox state: labels present, `INBOX` kept, no duplicate labels, a failed message never reported as done, and a re-run that does not touch finished actions.
