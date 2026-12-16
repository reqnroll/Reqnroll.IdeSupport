# Changelog

All notable changes to Reqnroll IDE Support (the Visual Studio extension, the VS Code extension and
the Rider plugin) are documented in this file. It is written for the people who use them.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/). Versions are
calendar-based (`<year>.<number>`) rather than [Semantic Versioning](https://semver.org/). Each
entry starts with the IDE it applies to and ends with its issue or pull request number and the
GitHub handle of each contributor. See [CONTRIBUTING.md](CONTRIBUTING.md#changelog) for how to add
an entry.

## [Unreleased]

## [2026.4] - 2026-12-16

### Fixed

- **All IDEs:** Binding discovery now uses the `reqnroll.json` beside the built test assembly when the project folder has none, so the binding assemblies named in a shared `reqnroll.json` that is copied to the output folder are found. (#1660 by @TJ111TJ, @clrudolphi)
- **All IDEs:** Step definitions are now found in .NET Framework test projects built for x86, and in projects that use an external binding assembly built for x86 (named in `reqnroll.json`). Before, discovery failed with a `BadImageFormatException` and only the steps in the project's own source were offered. (#1661 by @TJ111TJ, @clrudolphi)

## [2026.3] - 2026-12-09

### Added

- **Visual Studio:** Go to Step Definition and Go to Hooks now open a step definition or hook from a referenced binding assembly whose source is not on this machine (a DLL or NuGet package named in `reqnroll.json`), using Visual Studio's own Source Link, embedded source or decompilation. (#1402 by @clrudolphi, @TJ111TJ)
- **VS Code:** Breakpoints can be set on steps in `.feature` files. When you debug a test with the C# debugger, it stops at the step, and Step Into goes to the step definition. (#453 by @clrudolphi)
- **Rider:** Breakpoints can be set on steps in `.feature` files. When you debug a test, Rider stops at the step, and Step Into (F7) goes to the step definition instead of stepping over the step. (#1335 by @clrudolphi)
- **Rider:** Scenarios in `.feature` files get Rider's own test gutter marks, with its Run/Debug menu and pass/fail icons, and failed steps are marked after a run started from Rider's Unit Tests window or gutter. The Run lens is hidden where a gutter mark is shown, except on `Rule` lines. (#1340 by @clrudolphi)
- **Rider:** `.feature` files are coloured as soon as they open, before the language server is ready, and get comment/uncomment and spellchecking. (#1335 by @clrudolphi)
- **All IDEs:** The "Define step(s)" quick fix can now copy the generated step definitions to the clipboard instead of creating or changing a file. (#1400 by @clrudolphi)
- **All IDEs:** Formatting can keep repeated step keywords as written (a second `Given` is no longer changed to `And`): set `gherkin_normalize_repeated_keywords = false` in `.editorconfig`. (#1314 by @clrudolphi)
- **VS Code, Rider:** The Marketplace pages show what changed in each release (the Changelog tab in VS Code, "What's New" for Rider). (#1255 by @clrudolphi)
- **All IDEs:** A privacy policy explains what usage data the extensions send, what they don't, and how to turn it off. The Marketplace pages, the Visual Studio Welcome and Upgrade dialogs and the VS Code welcome page link to it. (#1599 by @clrudolphi)
- **All IDEs:** Each extension now includes a `THIRD-PARTY-NOTICES.txt` file with the licence and copyright notice of every third-party component it bundles. (#1505 by @clrudolphi)
- **Visual Studio:** The new Reqnroll project wizard offers .NET 11.0 as a target framework. (#1626 by @clrudolphi)

### Changed

- **Visual Studio:** Typing in very large `.feature` files (thousands of lines) is much smoother: colouring and diagnostics update about twice as fast and no longer stutter. (#1364 by @clrudolphi)
- **Visual Studio:** The LSP inspector log is no longer written by default. Set the `REQNROLLVS_TRACE_SERVER` environment variable to `messages` to turn it on. (#1364 by @clrudolphi)
- **VS Code:** Building a project no longer makes the extension reload the project once for every file the build writes under `bin/` or `obj/`. (#1234 by @clrudolphi)
- **Rider:** The plugin now targets Rider 2026.3. If you are still on Rider 2026.2, keep the last plugin version built for it. (#1426 by @clrudolphi)
- **Rider:** The language server restarts by itself after a crash, instead of leaving Reqnroll stopped until you click Restart. (#1290 by @clrudolphi)
- **VS Code:** The extension states that it does not run in Restricted Mode, so for a folder you have not trusted the Extensions view shows it as disabled, with the reason. (#1232 by @clrudolphi)
- **All IDEs:** Usage statistics are no longer sent for a solution or workspace that has no Reqnroll project, or for its projects that do not use Reqnroll. (#1247, #1331 by @clrudolphi)
- **Visual Studio, Rider:** The anonymous id sent with usage statistics is now kept per machine, in `%LOCALAPPDATA%\Reqnroll` on Windows, instead of following you to other machines. (#1246 by @clrudolphi)
- **Visual Studio:** New Reqnroll projects use Reqnroll 3.3.4, Microsoft.NET.Test.Sdk 18.12.0, MSTest 4.5.3, NUnit 5.0.0, NUnit3TestAdapter 6.4.0, xunit.runner.visualstudio 4.0.2 and TUnit 1.90.6. xUnit.v3 projects stay on 3.2.2, because 4.x no longer runs with plain `dotnet test`. (#1502, #1515 by @clrudolphi)
- **All IDEs:** The comment at the top of the test-outcome reporter files the extensions write into a test project's `obj` folder (`<Project>.csproj.reqnroll-ide.targets` and the generated reporter sources) no longer mentions an issue number. Existing files are updated the next time the project is loaded or built. (#1510 by @clrudolphi)
- **Visual Studio:** The extension no longer includes its own copies of `Microsoft.VisualStudio.Extensibility.Editor.Contracts`, `Microsoft.VisualStudio.ProjectSystem.Query`, `Microsoft.VisualStudio.Linux.ConnectionManager.Store`, `NuGet.VisualStudio` and `NuGet.VisualStudio.Contracts`. Visual Studio always loaded its own copies of these instead. (#1555 by @clrudolphi)

### Fixed

- **VS Code:** Test results now appear in `.feature` files in the installed extension. The package was missing the test logger and the Microsoft.Testing.Platform reporter, so `reqnroll.testOutcomes.enabled` had no effect. (#1632 by @clrudolphi)
- **All IDEs:** A request such as completion no longer goes unanswered when you type while the language server is still busy with a file you closed or a command you ran. Requests are also no longer rejected just because the document changed. (#1620 by @clrudolphi)
- **Visual Studio:** A new Reqnroll project that targets .NET Framework 4.7.2 or 4.8.1 now builds. Its step definitions file used C# syntax those targets do not support, and an xUnit.v3 project was also missing a required setting. (#1502 by @clrudolphi)
- **Visual Studio:** Rename Step no longer deletes `$0` from steps: `the price should be $0.0` used to become `the price must be .0`, and `$0` disappeared entirely, leaving the step unbound. The same applies to Comment/Uncomment, the "Define step(s)" quick fix and table formatting while typing. (#1587 by @clrudolphi)
- **Visual Studio:** In Visual Studio 2022, the CodeLens line above scenarios in `.feature` files shows its Run and hook lenses instead of staying blank, and test runs started from Test Explorer report their results to the editor. (#648 by @clrudolphi)
- **Visual Studio:** Rename Step no longer fails every time in Visual Studio 2022 with a "Method not found" error. (#1586 by @clrudolphi)
- **All IDEs:** Rename Step on a step definition written as a regular expression, such as `^I have (\d+) cukes$`, no longer writes regex text into `.feature` files. Renamed steps used to get the `^` and `$` anchors and escapes such as `\.` (`^I ate 3 cukes$`); they now read `I ate 3 cukes`. Optional parts such as `cukes?` or `(?:green )?` keep the text the step already had. Renaming by editing the step in the `.feature` file now works for these step definitions and keeps the anchors. When the rename changes a part that has no plain-text form for a step, the rename is refused with a message naming that step, and nothing is changed. (#1578 by @clrudolphi)
- **Rider:** "Define step(s)" puts a new step-definition class in the project's default namespace (its `RootNamespace`) when that differs from the project name, instead of a namespace named after the project. (#1577 by @clrudolphi)
- **All IDEs:** Rename Step keeps each parameter value in its place in `.feature` steps that leave out an optional part of a regular-expression step definition, such as the `(\d+ )?` in `^I have (\d+ )?(\w+) cukes$`. The values after the missing part used to move one place to the left, so the renamed step had them in the wrong positions. (#1579 by @clrudolphi)
- **All IDEs:** If the connection that brings live test results into the editor breaks, the language server no longer uses a full CPU core and writes the same error to its log thousands of times a second. In Visual Studio and Rider the next test run opens a new connection. (#1566 by @clrudolphi)
- **All IDEs:** Renaming a step by editing its text in a `.feature` file keeps a parameter in place when the step's value for it is empty, such as `""` for `"(.*)"`. The step definition used to get the parameter moved to the start of its text, and the same rename garbled the other steps that use it. (#1559 by @clrudolphi)
- **All IDEs:** Renaming a step from a step definition written with a raw string literal (`"""..."""`) no longer shows quote characters in the rename box, which became part of the step text when left in. The attribute also stays a raw string literal instead of being rewritten as a regular string with its backslashes doubled. (#1558 by @clrudolphi)
- **Visual Studio:** "Define step(s)" puts a new step-definition class in the project's default namespace (its `RootNamespace`) when that differs from the project name, instead of a namespace named after the project. (#1565 by @clrudolphi)
- **All IDEs:** The language server no longer stops now and then right after it reads a project's step definitions, which showed up as a lost connection followed by a restart. (#1504, #1596 by @clrudolphi)
- **All IDEs:** Step definitions are found in a test project for .NET Framework 4.8 or earlier on a machine that has .NET Framework 4.8 but not 4.8.1. They are now loaded with the project's own .NET Framework version, so they behave as they do when the tests run. (#1497 by @clrudolphi)
- **Rider:** Rider's own Rename (Shift+F6, the Refactor menu or the context menu) on a step in a `.feature` file now renames the step and its step definition, the same as "Reqnroll: Rename Step...". It used to show a rename box and then fail with "No step definition found at this position". (#1196 by @clrudolphi)
- **All IDEs:** When "Define step(s)" creates a new step-definition file, it puts it in the project's `StepDefinitions/` folder when there is one, as the earlier Visual Studio extension did. The quick fix title now shows where the new file will go, for example "Define missing step → new file StepDefinitions/PriceCalculationStepDefinitions.cs". (#1493 by @clrudolphi)
- **Rider:** Ctrl+click, Ctrl+B and F12 on a step in a `.feature` file go to its step definition on Rider 2026.3, instead of saying "Cannot find declaration to go to". (#1487 by @clrudolphi)
- **Visual Studio:** The Welcome and update dialogs now use the extension's name, "Reqnroll Extension for Visual Studio", instead of older names such as "Reqnroll for Visual Studio 2026", and the update dialog lists what changed since the version you had installed. (#1202, #1592 by @clrudolphi)
- **All IDEs:** A step definition, `[Scope]` or hook whose attribute argument is not a string literal (a constant, `nameof`, an interpolated string) is no longer misread before the project is built. (#1324 by @clrudolphi)
- **All IDEs:** Navigation and CodeLens now go to the right method when a binding is on an overloaded method, or in a class that shares its name with a class in another namespace. (#1402 by @clrudolphi)
- **All IDEs:** Run results for a Scenario Outline no longer list an example row that has since been edited away. (#1431 by @clrudolphi)
- **All IDEs:** When "Define step(s)" creates a new step-definition file, it uses a file-scoped namespace if `.editorconfig` sets `csharp_style_namespace_declarations = file_scoped`. (#1447 by @clrudolphi)
- **All IDEs:** Editing step definitions in a class library now updates the test projects that use it straight away, including after Rename Step. (#1413 by @clrudolphi)
- **Visual Studio:** Deleting a step definition file from a class library now also removes its steps from the test projects that use the library, instead of leaving them bound to the deleted file until the next build. (#1454 by @clrudolphi)
- **All IDEs:** Rename Step is refused, with the reason shown, for a step definition in a referenced assembly whose source is not part of the solution, instead of leaving the steps undefined. (#1386 by @clrudolphi)
- **All IDEs:** Step definitions are found in a test project that uses an assembly from a shared framework such as ASP.NET Core. (#1297 by @clrudolphi)
- **All IDEs:** Step definitions are found in a test project that targets a .NET version newer than .NET 10, such as .NET 11. (#1411 by @clrudolphi)
- **All IDEs:** When discovery from the compiled test assembly fails, or the project has not been built yet, steps are no longer shown as undefined until each step definition file is opened. (#1318 by @clrudolphi)
- **All IDEs:** The first requests after the language server starts no longer fail, which in a very large solution left the navigation bar and CodeLens empty for a few seconds. (#1355 by @clrudolphi)
- **All IDEs:** A project whose `AppConfig` points to a missing file no longer logs a warning on every reload. (#972 by @clrudolphi)
- **Visual Studio:** The language server is no longer relaunched (and failed) straight away after it was terminated from outside or while Windows is shutting down. (#1330 by @clrudolphi)
- **Visual Studio:** Format Document and Format Selection use the file's own indent settings, including `.editorconfig`, instead of always four spaces. (#1237 by @clrudolphi)
- **Visual Studio:** Format Document and its Undo no longer remove the colouring from the rest of the file. (#1392 by @clrudolphi)
- **Visual Studio:** After adding or deleting a line in a `.feature` file, the lines below no longer briefly show the wrong colours, and colouring no longer disappears for a moment while you type. (#1364 by @clrudolphi)
- **Visual Studio:** When Rename Step needs to change read-only files, you are asked about all of them first; if you decline, nothing is renamed. (#1206 by @clrudolphi)
- **Visual Studio:** A `.feature` CodeLens row no longer ends with empty entries on a line without hooks. (#1319 by @clrudolphi)
- **Visual Studio:** The Run and hook CodeLens follow a `.feature` file when it is renamed or saved under a new name. (#1033 by @clrudolphi)
- **Visual Studio:** Renaming, adding or deleting a folder updates the list of `.feature` and binding files straight away instead of after the next build. (#1235 by @clrudolphi)
- **Visual Studio:** Date-like text in a step is no longer changed when it is passed between the editor and the language server. (#1236 by @clrudolphi)
- **Visual Studio:** After an update, the "Welcome to Reqnroll" dialog shows only the changes since the version you had before, instead of the whole release history. (#1255 by @clrudolphi)
- **VS Code:** A log file that cannot be written (disk full, file locked) no longer causes an error in the extension host. (#1011 by @clrudolphi)
- **VS Code:** Test outcomes (`reqnroll.testOutcomes.enabled`) keep working after the language server restarts. (#1012 by @clrudolphi)
- **Rider:** Each solution's Reqnroll tool window shows only that solution's messages, and the window no longer opens empty. (#1429, #1430 by @clrudolphi)
- **Rider:** Hook lenses appear on the first `.feature` file opened, and clicking a lens after editing lines above it navigates to the right place. (#1334 by @clrudolphi)
- **Rider:** A project is no longer sent to the language server twice, or skipped, when a solution loads. (#988 by @clrudolphi)
- **Rider:** Loading a solution skips `node_modules` and `.git` folders and carries on when one project fails. (#993 by @clrudolphi)
- **Visual Studio:** The Run CodeLens on a scenario added before the first build shows "Run Scenario" after the build, instead of staying blank until a test outcome changed. (#1252 by @clrudolphi)
- **VS Code:** Rename Step says "lookup failed" with the reason when the language server request fails, instead of acting as if there were no step there, and CodeLens retries a request the server rejected because the file was still changing. (#1185 by @clrudolphi)
- **All IDEs:** The usage counts over step definitions update after a closed `.feature` file changes, for example after Rename Step, instead of keeping the old counts. (#1359 by @clrudolphi)
- **All IDEs:** Optional text in a Cucumber expression, such as the `(s)` in `I have {int} cucumber(s)`, is treated as fixed text and not as a parameter when steps are matched and renamed. (#1228 by @clrudolphi)
- **All IDEs:** Completion no longer fails when the editor asks for it at a position past the end of the line. (#1227 by @clrudolphi)
- **All IDEs:** A step definition that matches a step in more than one context (for example a `Background` step used by scenarios with different tags) is listed once, not once per context. (#1421 by @clrudolphi)
- **All IDEs:** The "Define step(s)" quick fix now gives the generated method a `DataTable dataTable` parameter when the step has a data table, and a `string multilineText` parameter when it has a doc string, so the binding no longer fails at run time with a parameter-count mismatch. (#1591 by @clrudolphi)
- **All IDEs:** The Reqnroll language server no longer keeps every request it has answered in memory, so its memory use no longer grows with each request during a long session. (#1619 by @clrudolphi)

## [2026.2] - 2026-10-25

### Changed

- **Rider:** The Run Test and Run Scenarios lenses save unsaved changes before running, so a run no longer uses the old file content. (#1147 by @clrudolphi)

### Fixed

- **All IDEs:** A non-English language set in `reqnroll.json` now takes effect. (#1280 by @clrudolphi)

## [2026.1] - 2026-10-21

Initial release of Reqnroll IDE Support: one shared Gherkin language server with an extension for
Visual Studio, VS Code and Rider.

### Added

- **All IDEs:** Syntax highlighting; keyword, step and tag completion; and errors for Gherkin syntax and for steps with no matching step definition, or more than one. (by @clrudolphi)
- **All IDEs:** Go to Step Definition, Find Hooks, Find Step Usages and Find Unused Step Definitions. (by @clrudolphi)
- **All IDEs:** Rename Step across `.feature` files and step definitions, and "Define step(s)" quick fixes for missing steps. (by @clrudolphi)
- **All IDEs:** Document and table formatting, comment/uncomment, folding and document outline. (by @clrudolphi)
- **All IDEs:** CodeLens with step usage counts, hook matches and Run Scenario(s), and inlay hints that show the bound step definition. (by @clrudolphi)
- **All IDEs:** Tags that match a `tagLinks` pattern, including SpecSync links, are clickable. (by @clrudolphi)
- **All IDEs:** A Reqnroll output window that shows what the extension is doing. (by @clrudolphi)
- **Visual Studio:** Run CodeLens shows the last pass/fail result of a scenario, including each Scenario Outline example and the failed step. (by @clrudolphi)

[Unreleased]: https://github.com/reqnroll/Reqnroll.IdeSupport/compare/v2026.4.2100...HEAD
[2026.4]: https://github.com/reqnroll/Reqnroll.IdeSupport/compare/v2026.3.2090...v2026.4.2100
[2026.3]: https://github.com/reqnroll/Reqnroll.IdeSupport/compare/v2026.2.1564...v2026.3.2090
[2026.2]: https://github.com/reqnroll/Reqnroll.IdeSupport/compare/v2026.1.1494...v2026.2.1564
[2026.1]: https://github.com/reqnroll/Reqnroll.IdeSupport/releases/tag/v2026.1.1494
