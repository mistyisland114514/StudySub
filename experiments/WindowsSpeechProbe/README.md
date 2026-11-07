# Windows Speech API bounded experiment

Separate from the accepted StudySub 0.2.15 runtime. Uses the project-local .NET 8
SDK; no Python baseline or main app dependency changes. No ZIP is created.

Pinned Microsoft.WindowsAppSDK.AI 2.5.4-experimental. The earlier
2.2.6-experimental package lacks the current SpeechRecognitionModelFactory class;
current build succeeds with intentional CS8305 experimental API warnings.

Run `./experiments/WindowsSpeechProbe/run-probe.ps1` for readiness only.
`-PrepareModel` additionally calls EnsureReadyAsync and may install a Windows AI
model. The user explicitly authorized this preparation on 2026-10-22; do not
extend that authorization to driver installation, certificate trust, execution
policy changes, application registration or microphone capture.

Current evidence (2026-10-22):
- Windows reported 10.0.26200.0, X64. Existing Windows App Runtime packages include
  2.5.1; presence alone does not establish speech-model readiness.
- Self-contained Windows App SDK, unpackaged probe calls GetReadyState successfully
  and receives NotReady. This establishes API activation only.
- Authorized EnsureReadyAsync returns Failure, extended HRESULT 0x8000FFFF;
  readiness stays NotReady. A second attempt with HRESULT diagnostics reproduces
  it. No additional blind retry. No successful model installation established.
- Official overview requires MSIX plus systemAIModels capability. Missing package
  identity/capability is a candidate cause, not a proven explanation of the
  generic HRESULT. Need supported packaging test before judging hardware/model.
- Batch-recognition path compiles but was not executed. Its file argument is
  restricted to synthetic-english.wav beside this probe. No audio device opens.
- A helper PowerShell synthetic-fixture script was blocked by the machine's
  execution policy. Policy was not changed. No synthesis/recognition comparison
  was completed, no private audio was read or uploaded.

Results: build/speech-api-probe/readiness-result.json,
preparation-result.json, preparation-progress.log (local generated artifacts).

Sources:
- https://learn.microsoft.com/en-us/windows/ai/apis/speech-recognition
- https://learn.microsoft.com/en-us/windows/windows-app-sdk/api/winrt/microsoft.windows.ai.speech.audioconfiguration.forprovider?view=windows-app-sdk-2.0-experimental
- https://learn.microsoft.com/en-us/windows/windows-app-sdk/api/winrt/microsoft.windows.ai.speech.speechaudioprovider.pushdata?view=windows-app-sdk-2.0-experimental

Input adapter candidate is SpeechAudioProvider + AudioConfiguration.ForProvider,
with 16 kHz/16-bit/mono PCM per Microsoft's experimental release announcement.
This is documented input support, not an end-to-end validated capture adapter.
Existing Windows Live Captions can include mic audio; new API is not mandatory
for that basic scenario. Do not replace the accepted app until comparison passes.

## Identity continuation

Sparse identity and executable manifest now exist. Unsigned installation was
rejected with 0x80073D2B; no successful registration. Signed test package prepared
under build/speech-api-probe, with seven-day file-only certificate. Import into
CurrentUser TrustedPeople requires the pending explicit approval. Never use Root,
change system policy, or import the private PFX. Do not distribute signing files.
`test-identity.ps1` validates the exact package hash/certificate before Register,
runs the owned probe via Run, and removes exact owned app/trust via Remove.

Program now supports --stream with the fixed fixture for caller-pushed PCM,
20ms paced chunks, recognizing/recognized timing. Compiled, not yet recognized.
`--fixture-check` validated 190880 mono PCM16 samples at 16kHz (11.93 seconds).
Normal-context SAPI synthesis with Microsoft Zira Desktop generated this fixture;
no speaker playback or recording occurred. Restricted sandbox voice enumeration
failed. The new implementation does not change execution policy.

Once registration is authorized, check packageIdentity in output before attributing
any changed readiness result to identity. A successful GetReadyState call alone
still does not demonstrate model preparation or isolated capture recognition.

## Final measured preparation result

Both requested trust approvals were received and exercised. CurrentUser trust
was rejected by deployment (0x800B0109) and rolled back. Temporary LocalMachine
TrustedPeople trust allowed registration; probe output confirmed real package
identity. Default and explicit en-US/CPU preparation still failed 0x8000FFFF.
Added official SDK.ML 2.3.5-experimental (project-local only), and initialized/
queried its provider catalog via --inspect-ml; preparation still failed. No EP
EnsureReady/EnsureAndRegister API called. Recognition did not run. No hardware
incompatibility conclusion from this generic error.

Final cleanup-result.json confirms no test app and no exact certificate in either
store. machine-test-trust.ps1 requires administrator approval and an ownership
receipt for removal; test-identity.ps1 -Action RegisterWithMachineTrust registers
the app only after trust is explicitly authorized and present. Remove deletes the
owned app; machine trust must be removed by the admin helper. User certificate
views may include the machine certificate, so remove from the actual owning store.

No installed legacy English SAPI recognizer was available for fallback comparison.
Main app still uses the accepted Windows-caption reader. No new audio-source UI
was shipped. See build/speech-api-probe/verified-outcome.json for evidence links.
