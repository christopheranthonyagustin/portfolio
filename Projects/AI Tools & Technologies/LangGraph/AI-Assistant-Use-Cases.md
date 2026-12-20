# AI Assistant and Jarvis Home use cases

These are judged from the project descriptions. The code of both projects was not reviewed.

## AI Assistant
| Use case | Fit | Simpler option |
|---|---|---|
| Meeting preparation | Low: a fixed sequence | n8n with calendar and Mindora search |
| Live meeting analysis | **Poor**: speed matters most, and each saved step adds delay | Keep in-process |
| Action items after a meeting | Medium: extract, check, approve, send | n8n approval pattern |
| Tool orchestration | Medium, if the model must choose among many tools | Direct calls while the list is short |
| Human approval | **Good**: LangGraph's strongest feature | n8n, or Microsoft Agent Framework in .NET |

The best candidate is **action items after a meeting with approval**. It is not urgent, has a clear pause for a person, and can be measured. n8n should be tried first because it is already running.

## Jarvis Home
| Use case | Fit | Reason |
|---|---|---|
| Multi-step commands | Low | Mostly fixed sequences; should work without a model |
| Device coordination | Low | Belongs in the home-automation layer |
| Recovery from failed actions | Medium | Retrying is easy; knowing whether a device already acted is the hard part, and LangGraph does not solve it |

A resumed step can run twice. For a lock or a heater, every action must first check the device's real state.
