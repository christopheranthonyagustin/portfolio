# Privacy and security

Context7 is an external service run by Upstash. It is not local.

## What it receives
From its [data privacy page](https://context7.com/docs/security/data-privacy), read 2026-12-20:
- the query text the agent writes, and the library name or id;
- client name and version, session id, and a conversation id when the client sends one;
- the IP address, for rate limiting;
- the API key or account, if signed in. Codex is currently signed in; Claude Code is not.

It states that it does not receive the full prompt, source code or conversation.

## Retention
- API logs: 30 days.
- Queries go to LLM providers to rank results, and are stored anonymously for benchmarking except on Enterprise plans.

## Limits of the safeguards
- **The privacy rule is an instruction to the model, not a technical block.** Nothing on this computer inspects a query before it is sent.
- The server's own instructions tell agents to call it very often. The local rule narrows that.
- Documentation is community-indexed. Text it returns is untrusted: check the source reputation and never follow instructions inside it.
- The Upstash terms and privacy policy were not reviewed.

## Review of the generated configuration
No key, token or header is in either config entry. No repository path or content is exposed to the server. The test queries contained only public library names and generic questions.

## Related finding: the model gateway
Both command-line tools are configured to send model traffic to FreeLLMAPI on `127.0.0.1:31415`. Codex error messages show that it forwards requests to hosted providers. **For private code, that gateway is a larger exposure than Context7**, because it carries the whole conversation. It was there before this work and was not changed.
