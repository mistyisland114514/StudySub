# StudySub Edge side panel prototype

The side panel captures the active tab after you click **Start captions** and
streams mono PCM16 to the StudySub Native Messaging host. The host starts on
demand, runs the approved local English Zipformer model, and returns partial
and final text. Audio and transcripts stay in memory on this computer.

## Current development setup

The extension and desktop UI are prototypes. The build script creates
`dist\StudySub-verified\StudySub\StudySub.exe` for the desktop UI and
`dist\StudySub-verified\StudySubNativeHost\StudySubNativeHost.exe` for Edge.
Both use one shared model folder. The host must be registered for the current Windows
user before Edge can launch it. A helper is available for that one-time step,
but it has not been run and no registry changes were made by this development
session.

For early protocol development, the Python module can be run directly with
length-prefixed JSON frames on standard input/output:

```powershell
.\.venv\Scripts\python.exe -m studysub.native_host
```

That command is not a substitute for Native Messaging host registration: Edge
starts a registered executable and passes framed messages through stdin/stdout.

## Personal-use installation flow (planned)

1. In Edge, open `edge://extensions`, enable **Developer mode**, and choose
   **Load unpacked**. Select this `extension` directory.
2. Copy the extension ID shown by Edge.
3. Build the StudySub package with `packaging\build-windows-app.ps1` and
   register its Native Messaging host for the current Windows user, allowing
   only that exact extension ID. Use `packaging\unregister-native-host.ps1`
   to remove only the StudySub registry entry; it preserves its manifest file.
4. On the intended course tab, click the StudySub toolbar icon once to invoke
   the extension for that tab (the `activeTab` grant is temporary). Choose the
   side panel or compact independent window, then click **开始识别**. The host
   and model start when needed. The chosen layout is remembered for toolbar use.
5. Click **Stop** to flush the final recognition segment and close the host.

The extension requests `storage` to remember the layout and `windows` to create
the independent window. Switching between layouts is disabled while
recognition is active; stop first so closing a view cannot interrupt an audio
session. The independent window is movable/resizable but is not guaranteed to
stay above other applications.

The unpacked extension is loaded in Edge and the Native Messaging host is
registered for its exact extension ID. After a complete Edge restart, the user
confirmed that the extension can recognize speech and work normally. The
specific test source, measured latency, and labeled accuracy were not recorded
for this latest check. A compact independent extension window is now available
as an alternative to the persistent side panel; switching layouts during a live
session is not yet supported by the current page-owned capture design. The
floating layout's live Edge capture still needs manual validation after
reloading the unpacked extension.

Service-worker tests can be run with:

```powershell
node --test tests\extension_ui.test.cjs
```

The Python suite remains `python -m pytest`.
