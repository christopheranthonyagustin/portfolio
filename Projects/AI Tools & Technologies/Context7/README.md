# Context7

Context7 gives coding agents current documentation for public libraries. It is a developer tool only: nothing in Mindora uses it or depends on it.

| Item | Status (2026-12-20) |
|---|---|
| Claude Code | Implemented and verified: 8 of 8 libraries in new sessions |
| Codex: configuration and connection | Implemented and verified: 8 of 8 libraries through Codex's own MCP connection |
| Codex: use by the model in a session | **Blocked** with the current model gateway (FreeLLMAPI). See [Test-Results](Test-Results.md) |
| Codex with an OpenAI model | Not tested: the ChatGPT usage limit was reached and resets on 15 January 2027 |
| API key | Not used; none is stored |

- [Installation](Installation.md): what was installed, and how to undo it
- [Configuration](Configuration.md): the exact entries and instruction files
- [Privacy and security](Privacy-and-Security.md): what leaves this computer
- [Test results](Test-Results.md)
