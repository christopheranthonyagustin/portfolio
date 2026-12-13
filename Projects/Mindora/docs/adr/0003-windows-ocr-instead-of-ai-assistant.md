# ADR 0003: Windows OCR for images instead of reusing AI-Assistant code

- Status: Accepted
- Date: 2026-12-06

## Context
The brief suggested reusing image-to-text code from the existing AI-Assistant project in the vault. Inspection showed that project has no local OCR. Its only image path calls the paid Gemini API. The brief forbids paid APIs.

## Decision
- Use the built-in Windows OCR engine (`Windows.Media.Ocr`) behind the `IImageToText` interface.
- Video frames are sampled with ffmpeg and read by the same engine.
- Audio and video speech uses whisper.cpp (`whisper-cli.exe`, `ggml-base.en`), run as a local process.

## Consequences
- OCR is free, offline and needs no download, because the language comes from Windows language packs.
- Accuracy is good for printed text and weak for handwriting. This is documented in known limitations.
- If no OCR language is installed, images are recorded as `Unavailable`, not as a false success.
