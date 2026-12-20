// Synthetic coding-session memories for four invented projects that only share their names with real ones. No real decisions, code or data.
export const memories = [
 // [key, project, agent, type, text]
 ['min-db', 'Mindora', 'claude-code', 'architecture', 'Decision: the synthetic note index stores vectors with cosine distance because scores stay comparable between short and long notes.'],
 ['min-retry', 'Mindora', 'claude-code', 'workflow', 'Workflow: failed import jobs are retried three times with a doubling delay, then moved to the review list.'],
 ['min-chunk', 'Mindora', 'codex', 'architecture', 'Decision: chunk size is 700 characters with an overlap of 90 characters for the import worker.'],
 ['min-bug', 'Mindora', 'claude-code', 'bug', 'Error SYN-1042 database is locked during nightly import. Attempt 1: longer timeout, failed. Attempt 2: fewer workers, failed. Verified resolution: switch the database to write-ahead logging and use a single writer queue.'],
 ['min-test', 'Mindora', 'codex', 'fact', 'Test run 58 finished with 212 passed and 3 skipped after the parser change.'],
 ['jar-bus', 'Jarvis Home', 'claude-code', 'architecture', 'Decision: lights and switches talk over an MQTT broker on port 1884 with retained messages switched off.'],
 ['jar-wake', 'Jarvis Home', 'codex', 'preference', 'The wake word threshold is 0.62 in the kitchen because the fan causes false triggers.'],
 ['jar-bug', 'Jarvis Home', 'claude-code', 'bug', 'Error SYN-2077 thermostat shows offline after midnight. Attempt: restart the bridge, came back for one day. Verified resolution: renew the network lease every six hours in the bridge service.'],
 ['jar-scene', 'Jarvis Home', 'codex', 'workflow', 'Workflow: a new scene is first tested in the simulator room, then enabled per room.'],
 ['ai-audio', 'AI Assistant', 'claude-code', 'architecture', 'Decision: meeting audio is captured at 16 kHz mono and split into 20 second segments.'],
 ['ai-overlay', 'AI Assistant', 'codex', 'bug', 'Error SYN-3310 overlay window flickers on the second monitor. Attempt: disable transparency, no change. Verified resolution: create the window with the scaling factor of the target monitor.'],
 ['ai-summary', 'AI Assistant', 'claude-code', 'workflow', 'Workflow: a meeting summary is drafted first and only sent after a person approves it.'],
 ['car-rank', 'CareerOps', 'codex', 'architecture', 'Decision: job posts are ranked by skill match first and by posting date second.'],
 ['car-dedupe', 'CareerOps', 'claude-code', 'bug', 'Error SYN-4125 the same job post appears twice. Attempt: compare titles, removed valid posts. Verified resolution: compare the normalised company name together with the posting number.'],
 ['car-export', 'CareerOps', 'claude-code', 'workflow', 'Workflow: the weekly report is exported as a spreadsheet every Friday at 17:00.'],
 ['doc-wal', 'Mindora', 'import', 'fact', 'Technical document: database journal guide, section 4. In write-ahead logging mode readers do not block the writer, and only one writer can commit at a time.'],
 ['doc-mqtt', 'Jarvis Home', 'import', 'fact', 'Technical document: broker handbook, chapter 2. A retained message is delivered to every new subscriber as soon as it subscribes.'],
];
// [project, question, wanted keys, kind]
export const queries = [
 ['Mindora', 'which distance did we choose for the note index vectors', ['min-db'], 'direct'], ['Mindora', 'how often are failed import jobs retried', ['min-retry'], 'direct'], ['Mindora', 'chunk size and overlap for the import worker', ['min-chunk'], 'direct'],
 ['Mindora', 'SYN-1042 database is locked resolution', ['min-bug'], 'debug'], ['Jarvis Home', 'SYN-2077 thermostat offline after midnight fix', ['jar-bug'], 'debug'], ['AI Assistant', 'SYN-3310 overlay flickers second monitor', ['ai-overlay'], 'debug'], ['CareerOps', 'SYN-4125 duplicate job post resolution', ['car-dedupe'], 'debug'],
 ['Jarvis Home', 'MQTT broker port', ['jar-bus'], 'direct'], ['Jarvis Home', 'kitchen wake word threshold', ['jar-wake'], 'direct'], ['AI Assistant', 'audio sample rate for meeting capture', ['ai-audio'], 'direct'], ['CareerOps', 'how are job posts ranked', ['car-rank'], 'direct'], ['CareerOps', 'when is the weekly report exported', ['car-export'], 'direct'],
 ['Mindora', 'why does the nightly job complain that storage is busy', ['min-bug'], 'reworded'], ['Jarvis Home', 'heating control loses connection overnight', ['jar-bug'], 'reworded'], ['AI Assistant', 'does anybody sign off the recap before it goes out', ['ai-summary'], 'reworded'], ['CareerOps', 'ordering of vacancies', ['car-rank'], 'reworded'], ['AI Assistant', 'how long is each recording piece', ['ai-audio'], 'reworded'],
 ['Mindora', 'database locked fix and what the journal guide says about write-ahead logging', ['min-bug', 'doc-wal'], 'combined'], ['Jarvis Home', 'retained messages decision and broker handbook explanation', ['jar-bus', 'doc-mqtt'], 'combined'],
];
// Nothing in memory answers these.
export const missing = [['Mindora', 'which cloud region hosts the production cluster'], ['Mindora', 'what did we decide about the mobile app colours'], ['Jarvis Home', 'garage door motor brand'], ['Jarvis Home', 'which error did the vacuum robot report'], ['AI Assistant', 'licence fee agreed with the translation vendor'], ['AI Assistant', 'decision about the payment provider'], ['CareerOps', 'salary negotiated for the second offer'], ['CareerOps', 'which database does the import worker use'], ['Mindora', 'resolution of error SYN-9999'], ['Jarvis Home', 'kubernetes ingress timeout']];
// [name, first text, corrected text]
export const corrections = [
 ['same wording, new port', 'For the CareerOps synthetic service we agreed that the status page listens on port 7001 and refreshes every minute.', 'For the CareerOps synthetic service we agreed that the status page listens on port 7002 and refreshes every minute.', 'status page port', 'CareerOps'],
 ['reworded reversal', 'We will use polling to fetch device state in Jarvis.', 'Polling was dropped. Device state in Jarvis now arrives through push events.', 'polling or push for device state', 'Jarvis Home'],
 ['short reversal', 'Cache the summaries on disk.', 'Do not cache the summaries on disk, keep them in memory only.', 'cache summaries on disk', 'AI Assistant'],
];
export const lookalikes = ['The nightly backup for service Alpha runs at two in the morning and keeps seven copies on the second drive.', 'The nightly backup for service Beta runs at two in the morning and keeps seven copies on the second drive.'];
