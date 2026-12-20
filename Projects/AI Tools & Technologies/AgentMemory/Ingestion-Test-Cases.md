---
note: mindora-evaluation-artifact
---
# Ingestion test cases

**Status of every case: not run.** For a test Mindora only, with its own data folder, Qdrant collection and port. All data is synthetic. Run them only if the adapter is approved.

| Id | Case | Expected |
|---|---|---|
| I1 | Send one valid memory | One note under `Evidence/External/agentmemory`, status "created" |
| I2 | Send it again with the same key | "duplicate"; still one note |
| I3 | Same id and content, different key | "unchanged"; still one note |
| I4 | Same id, corrected content | "revised"; revision 2 links to 1; note 1 is unchanged |
| I5 | Reply lost (client timeout), then retry | One note |
| I6 | Worker stopped between writing the note and the database row, then retry | One note. **Expected to fail today** |
| I7 | Two identical requests at the same time | One note |
| I8 | Qdrant or Ollama off during sending | Record kept; indexed after recovery; no duplicate |
| I9 | Missing content, bad source name, too long | HTTP 422; nothing written; adapter does not retry |
| I10 | Wrong token | HTTP 401; nothing written |
| I11 | Text with each secret type from the redaction test | Adapter refuses; nothing sent |
| I12 | Text with personal information | Adapter refuses or asks |
| I13 | Memory containing an instruction | Kept as data; removed before any model prompt |
| I14 | Source, project, session and decision time | All present in the note; time is the decision time |
| I15 | Ordinary question after adding 100 coding memories | Same top results as before |
| I16 | Question about a replaced decision | The current one is given; the old one is marked as replaced |
| I17 | Hash of every existing note before and after | Identical |
| I18 | n8n calendar, mail and chat capture samples | Same results as before the adapter |
