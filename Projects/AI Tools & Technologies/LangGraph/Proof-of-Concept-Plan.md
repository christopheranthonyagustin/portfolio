# Proof-of-concept plan

**Status: not started. Needs the owner's approval, and is not recommended now.**

## Question
Does LangGraph handle an approval workflow more reliably, or with less work, than n8n?

## Scope
Synthetic meeting transcript → extract action items → check them → wait for approval → write to a local test file. Built twice: LangGraph with SQLite, and n8n. No Mindora, no real meetings, no message sent.

## Limits
Own folder and environment, pinned versions, the installed `llama3.2:3b` only, no LangSmith, about two days of work.

## Tests
| Test | Pass |
|---|---|
| Stop the process at each step, 20 times | No lost run and no repeated action |
| Approve after a restart | Continues correctly |
| Reject, then edit | Nothing written without approval |
| Model returns bad output | Retried, then stopped with a clear error |
| Network check | No outside connection |
| Extra time per step | Under 50 ms without the model |
| Memory | Under 250 MB |
| Work | Lines of code and hours for both versions |

## Decision
Adopt only if LangGraph passes everything **and** n8n fails a test or needs clearly more work. Otherwise keep n8n.
