# Debug Mode Guidance

The repository currently has no implementation or diagnostics; these are future checks from the supplied, unimplemented specification.

- Acceptance target is a warning-free build for `net10.0-windows`; no build command exists until a project file is added.
- Verify launching the built executable displays a GUI without a console window.
- For watcher/logging issues, verify background events reach UI updates only via `Application.Instance.AsyncInvoke`, and check that rapid events do not freeze the UI.
- Check timestamps (`[HH:mm:ss]`), newest-entry auto-scroll, no-wrap horizontal/vertical scrolling, and retention of no more than 1,000 lines after sustained logging.
- Check resize behavior, right-aligned Close button, text selection and Ctrl+C, and that Close quits the application.
- No test framework, test data, logging sink, or debug command has been discovered; do not claim these exist.
