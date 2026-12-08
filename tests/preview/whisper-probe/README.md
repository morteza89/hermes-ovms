# Live Whisper probe

This opt-in Windows machine-local integration diagnostic requires an existing verified deployment, the packaged Hermes CLI worker, a US English SAPI voice, and a configured `whisper-large-v3-int4-ov` model alongside the deployed turbo model. It is not a CI test and does not install or configure models.

Run only after the Preview launcher supports `chat-whisper` with `--isolated-home`, `--hermes-command`, `--wav`, and `--result`:

```powershell
& .\tests\preview\whisper-probe\run.ps1 -PreviewExecutable 'C:\absolute\path\to\Preview.exe'
```

The harness refuses occupied TCP ports 18084 and 18085, creates a GUID directory in `%LOCALAPPDATA%\Temp`, runs both aliases sequentially with distinct fresh Hermes homes, and removes only that directory. It does not stop existing processes or touch the user's Hermes home. Each worker transcribes only the generated WAV through the installed Hermes transcription dispatcher. The result contains the provider, transcript, success flag, and enrolled Hermes worker PID, but no credentials. Successful runs require the known sentence and no remaining enrollment record or listening Whisper ports.