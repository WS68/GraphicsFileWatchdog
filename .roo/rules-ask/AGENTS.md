# Ask Mode Context

- The workspace was empty when inspected. The user's technical specification describes intended behavior, not code that currently exists.
- Intended stack is .NET 10 Windows x64 with Eto.Forms and Eto.Platform.Windows 2.9.0+; the Windows backend is a v1 choice, while UI/business logic should remain portable to future GTK and Cocoa backends.
- The product goal is recursive directory monitoring and real-time conversion to a graphic format. The specification does not identify source/target formats, converter selection, settings persistence, or failure/retry behavior; describe these as open requirements rather than inventing answers.
- Build, lint, test, single-test, and run commands are not available because no project or test configuration exists.
- The requested log contract is `[HH:mm:ss] <message>`, UI-thread dispatch via `Application.Instance.AsyncInvoke`, and a rolling maximum of 1,000 lines. These are targets, not verified behavior.
