# Configuration and argument templates

## Configuration file

Put `settings.json` beside `gfwdog.exe`. Optionally, put `.gfwdog.json` in the watched root or in any subdirectory. For each file, the application finds the nearest `.gfwdog.json` in its directory or an ancestor down to the watched root, logs `using <full path>` once for each selected local file, then merges that file with the global file unless its `ignoreGlobals` is `true`. Local files never inherit or merge with another local file: the nearest one completely replaces the parent's local layer, including disabled extensions and `ignoreGlobals`. Edits in the root or a known directory require a restart. New subdirectories are read when first discovered. A missing required, unreadable, or invalid root configuration prevents monitoring; an invalid subdirectory configuration skips that directory and its descendants with a log message. Both files use strict UTF-8 JSON without a BOM: property names are double-quoted, comments and trailing commas are invalid, and duplicate or unknown properties are rejected. JSON escaping is distinct from argument-template quoting: for example, write `\\` in JSON to represent one backslash in a Windows path.

Minimal example:

```json
{
  "extensions": {
    "puml": {
      "exe": "java",
      "args": "plantuml.jar %f -tsvg"
    },
    "drawio": {
      "exe": "C:\\Program Files\\Drawio\\drawio.exe",
      "args": "%f -export %d%n.svg"
    }
  }
}
```

`extensions` is an object. In global settings it must contain at least one converter; in local settings it may be empty. Each key is an input extension without a leading dot; keys cannot be empty, contain whitespace, path separators, wildcard characters, or dots. Matching is case-insensitive and uses the final filename extension. Files without a mapped extension are ignored. Each converter definition requires a nonempty `exe` and an `args` string; an empty `args` value is valid.

Each converter may also specify the boolean `utf8errors`. When absent or false, its standard error is decoded with the Windows system ANSI code page; when true, UTF-8 is used instead. Configure the converter or script to emit the selected encoding. Windows console OEM code pages such as CP866 can differ from ANSI. This setting does not change the encoding of configuration files or force the child process to use an encoding.

For example: `"puml": { "exe": "java", "args": "plantuml.jar %f -tsvg", "utf8errors": true }`. A local replacement is a complete definition, so an omitted flag defaults to false rather than inheriting the global flag.

The local file accepts optional boolean `ignoreGlobals` and supports full per-extension replacement and disabling. A selected local converter replaces the global converter for that extension as a whole; local `null` disables a globally configured extension. Extension matching in this merge is case-insensitive. An empty local `extensions` object is valid and, if no global converters remain, the final empty mapping means no files are converted. A nearer local file completely replaces an ancestor local file; it does not merge with it. For example, if the root sets `ignoreGlobals` to `true` and a subdirectory provides a local file without `ignoreGlobals`, the subdirectory uses the global settings again.

Example local file:

```json
{
  "extensions": {
    "puml": { "exe": "local-plantuml", "args": "%f -tsvg" },
    "drawio": null
  }
}
```

To run without a global file, set `ignoreGlobals` to `true` and provide local extensions (or an empty object):

```json
{
  "ignoreGlobals": true,
  "extensions": { "puml": { "exe": "java", "args": "plantuml.jar %f -tsvg" } }
}
```

When the selected local file's `ignoreGlobals` is absent or false, global `settings.json` remains required and is validated. Only the nearest local file applies to a file: root, sibling, and ancestor local files do not merge with it. The configuration file named `.gfwdog.json` is never treated as a conversion input. A local file in the watched root must be valid at startup and cannot be a symlink or reparse point. A local file in a subdirectory that is invalid, unreadable, or a reparse point skips that directory's entire subtree with a log entry; sibling directories still work, and descendants do not fall back to a different local file. The depth-15 discovery limit also limits local-file lookup. Converter processes still run from the application directory, and explicit relative executable paths are still resolved there.

`exe` is a program name or an explicitly named executable/command/batch script—not a full shell command—and macros are not expanded in it. A bare name such as `java` is passed to the standard process-launch mechanism unchanged: the application does not search directories, probe suffixes, or test existence in advance. Lookup is therefore platform-dependent. Prefer a full path when deterministic selection matters. An explicit relative path that contains a directory component is resolved once against the application directory, never the watched directory. Missing programs are reported when a conversion tries to launch them; later conversions try again.

The example illustrates configuration syntax only. It does not install or guarantee `java`, PlantUML, or Drawio; provide any program, files, and licenses required by your chosen converter yourself.

## Argument macros

The template is split into arguments before expansion. Recognized macros are:

| Macro | Expands to |
| --- | --- |
| `%f` | Absolute normalized input-file path. |
| `%n` | Base filename, without its final extension or directory. |
| `%d` | Absolute input parent directory, with one trailing native separator. |
| `%s` | Input parent relative to the captured launch directory, with a trailing native separator unless empty. If the parent is the launch directory, this is empty; if paths are on incompatible volumes, conversion fails only when `%s` is used. |
| `%e` | Final extension including the leading dot, preserving filename spelling. |
| `%%` | A literal percent sign. |

For example, the template `%f %n.svg` has two file arguments. For `C:\docs\my diagram.puml`, they expand to `C:\docs\my diagram.puml` and `my diagram.svg`. The suffix `.svg` belongs to the second argument; it is not split off. A composite token such as `%d%n.svg` is likewise one argument. Any token containing a file macro is treated as a whole file argument, including literal prefixes/suffixes and adjacent macros. Expansion happens once per token: values are not split again on spaces or expanded recursively.

Use double quotes in the template to group literal spaces, for example `--label "my diagram" %f`. Quotes are removed during parsing. After expansion, the entire argument value is placed in double quotes if it contains a space; this applies to file and ordinary arguments. Do not quote only a macro substitution. Template quoting does not add another layer of quotes. Empty quoted template arguments are retained. Single quotes are ordinary characters, not quoting syntax. The template uses Windows-style double-quote/backslash parsing; malformed quotes and unknown percent sequences are configuration errors.

Example for two independently quoted file arguments:

```text
Template: %f %n.svg
Input:    C:\docs\my diagram.puml
Arguments: "C:\docs\my diagram.puml" "my diagram.svg"
```

## Program examples

These are valid configuration shapes using process fixtures exercised by the Windows integration tests. Replace paths with programs and scripts you trust and have installed. The fixture executable is built by the test project; it is not a converter bundled with the application.

### EXE

```json
{
  "extensions": {
    "puml": {
      "exe": "C:\\Tools\\ProcessStub.exe",
      "args": "%f %n.svg"
    }
  }
}
```

The integration fixture captures arguments for an input named `diagram 世界.puml`: the absolute input path, `diagram 世界.svg`, then its fixture marker arguments. This exercises a native executable, Unicode, and a whole filename argument with a suffix. The configured EXE fixture path must point to a real executable in your installation; the test's ProcessStub is not distributed with the application.

### CMD or BAT

Specify the script extension explicitly and use a script path as `exe`; put ordinary script arguments in `args`:

```json
{
  "extensions": {
    "puml": {
      "exe": "C:\\Tools\\fixture script.cmd",
      "args": "%d%n.svg"
    }
  }
}
```

The P049 integration fixtures use the same shape with both `.cmd` and `.bat` and ordinary names, including a script path with spaces. They observe the application working directory, two separate file arguments, and actual exit codes 0 and 23. The composite `%d%n.svg` is verified as one argument with a literal suffix, while `%f %n.svg` yields two arguments; an expanded value containing spaces is quoted around its whole value. Unicode and spaces in names are already covered by earlier fixtures. The application invokes the Windows command interpreter for the named script.

V1 supports ordinary names, Unicode, and spaces, but does not implement advanced escaping, pre-launch special-character or special-token rejection, or shell-injection protection. Shell-sensitive characters are not guaranteed to be transmitted literally; shell pipelines and redirection are not supported, and their accidental interpretation is not prevented. Use only trusted configuration and trusted input names. Do not treat this simple CMD/BAT path as a security boundary.

## Limits

Configuration has no hot reload, environment-variable expansion, or converter chains. Optional per-directory `.gfwdog.json` overrides are resolved from the nearest file in each directory or ancestor; edits to known directories require restart. No custom executable search or advanced argument escaping is provided. Output format and converter policy are selected by your own configured program; this application does not supply an external converter.
