# ADR 0008: Layered dedup and its thresholds

- Status: Accepted
- Date: 2026-12-06

## Decision
Dedup runs in layers, and the first match wins:
1. Identity (same path, turn or URL), then the content SHA-256 and the normalized fingerprint. These give Skip or Update.
2. The same SHA-256 under another identity: **Link**.
3. The same normalized fingerprint: **Link**. This covers formatting-only differences.
4. Near-duplicates are measured by word 3-shingle Jaccard against candidates pre-filtered by SimHash (Hamming ≤24) or related titles. The text compared excludes YAML frontmatter.
   - Jaccard ≥ **0.80** gives a **MergeProposal**. Both sources are kept.
   - Jaccard ≥ **0.45** where facts are *replaced* (each side has numbers, dates or versions the other lacks) or the negation count differs gives a **Conflict**. Both are kept and marked Disputed.
5. Semantic cosine ≥ **0.92** (bge-m3) gives a proposal only.

Similarity never deletes or merges anything automatically.

## Why these numbers
- 0.80 separates "same note lightly edited" from "same topic" in the test corpus. Very short notes (under about 40 words) rarely reach 0.80 after an edit, which is accepted, because they are cheap to keep twice.
- The conflict threshold is lower because a changed value breaks the 3 shingles around it.
- All thresholds are settings (`Dedup.*`).
