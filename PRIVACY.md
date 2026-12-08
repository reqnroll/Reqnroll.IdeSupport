# Privacy policy: Reqnroll IDE extensions

This policy covers the Reqnroll extensions for Visual Studio, Visual Studio Code and JetBrains Rider, built from this
repository. It explains what usage data (telemetry) the extensions send, why, and how to turn it off.

Reqnroll is maintained by an open-source community. The extensions are free, and the data collected is used only to
improve them and Reqnroll.

## What we collect

The extensions send anonymous usage and error events. The full list of events and their properties is in the
[telemetry events inventory](docs/Telemetry-Events-Inventory.md). In short:

- **Which features are used and how often.** For example, that Go To Definition ran on a step, and periodic counts of
  how often each feature was used. These are counts, not the text you worked on.
- **How fast the extension responds.** Timings for operations such as completion or semantic colouring.
- **What your projects look like, in aggregate.** For example, the number of feature files, the target framework, the
  Reqnroll version and the unit-test framework, and version, a project uses.
- **Install, upgrade and daily-use events.** These tell us how many installations there are and how quickly they
  upgrade.
- **Errors in the extensions themselves.** When an extension or its language server hits an unexpected error or crashes,
  we receive:
  - the type of the error, for example `NullReferenceException`;
  - the error message, with any file paths, URLs and quoted text removed;
  - the stack trace, showing only the extension's own code. Every other entry, including any from your code, is
    replaced by `[external]`.

  Problems in your own work, such as build errors, failing tests or mistakes in your feature files, are not reported
  as errors.
- **Your system, in broad terms.** In every IDE: the operating system (Windows, macOS or Linux), the CPU architecture
  (for example x64 or Arm64) and the .NET runtime version the language server runs on. Never your machine's name.
- **Context on every event.** A timestamp, the IDE and its version, the extension version, a random id for the current IDE session,
  and an installation id (see below). In VS Code, VS Code's telemetry library also adds its standard context, such as
  the operating system and its version, and VS Code's own session and machine ids.

### What we do not collect

We do not collect identifying information. We do not collect file paths, project or solution names, file contents,
step text, test names, user names or email addresses.

Telemetry is sent to Microsoft Azure Application Insights. Application Insights uses the IP address the data arrives
from to look up an approximate location (country, region and city) and then discards the address; it is not stored.

### The installation id

Each event carries an installation id: a random value created on your machine, used to count installations and to see
how they upgrade. It is not linked to you, your account or your machine's name, and one person using two IDEs counts as
two installations.

- Visual Studio keeps it in `%LOCALAPPDATA%\Reqnroll\installationid`.
- Rider keeps it in a `rider-installationid` file in the Reqnroll application folder (`%LOCALAPPDATA%\Reqnroll` on
  Windows).
- Visual Studio Code uses its own anonymous machine id (`vscode.env.machineId`).

The id is created only when the first event is actually sent.

## When data is sent

Usage data is sent only for a solution or workspace that uses Reqnroll. Until the extension finds such a project, events
are held back; they are sent once it finds one, and dropped if it doesn't. Events about a single project are sent only
for projects that use Reqnroll, contain feature files, or have step definitions or hooks.

A few events are sent even before a Reqnroll project is found, because they concern the extension itself rather than
your projects: errors in the extensions (as described above), installs and upgrades, and the language server failing to
start or stopping unexpectedly.

## Where the data goes and who can read it

The data is stored in an Azure Application Insights resource owned by the Reqnroll project. Only the Reqnroll core
maintainers can read the raw data. We do not sell it, pass it on, or use it for advertising.

We keep the data only as long as we need it to improve the extensions, but not longer than 90 days, and then delete it.

We publish summaries of our usage statistics, usually monthly: see the
[statistics posts on reqnroll.net](https://reqnroll.net/tag/statistics/).

## Why we ask you to leave it on

Reqnroll, and the extensions, are free, open-source tools. The data tells us which features people use, what is slow
and what breaks, so we can spend our time where it helps most. We respect your choice to turn telemetry off, and we ask
you to support the project by leaving it on.

## How to turn telemetry off

- **All three IDEs:** set the environment variable `REQNROLL_TELEMETRY_ENABLED` to `0` for the IDE process, then
  restart the IDE.
- **Visual Studio Code:** the extension also follows VS Code's own telemetry setting. Setting `telemetry.telemetryLevel`
  to `off` turns off Reqnroll telemetry as well.

The extensions can also write a local log of the events they would send (`REQNROLL_TELEMETRY_DEBUG_LOG`). That log is
for troubleshooting, and it never leaves your machine.

## Contact

For questions about this policy or about your data, contact us through
[reqnroll.net/contact](https://reqnroll.net/contact/).

## Changes to this policy

We update this policy when the extensions change what they send or how you control it. The history of this file on
GitHub shows every change.
