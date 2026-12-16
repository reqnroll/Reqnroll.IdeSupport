# Reqnroll IDE Support

[![CI](https://github.com/reqnroll/Reqnroll.IdeSupport/actions/workflows/ci.yml/badge.svg)](https://github.com/reqnroll/Reqnroll.IdeSupport/actions/workflows/ci.yml)

IDE support for [Reqnroll](https://reqnroll.net/), the open-source .NET test automation tool for
Behavior Driven Development, in Visual Studio, VS Code and Rider. One shared language server gives
all three the same Gherkin editing experience.

It provides syntax highlighting and diagnostics, completion, navigation between steps and step
definitions, step definition scaffolding, step rename, formatting, and running scenarios from
`.feature` files. Some features differ by IDE.

> **Status:** Preview. These extensions are not yet the recommended replacement for the
> [Visual Studio extension](https://github.com/reqnroll/Reqnroll.VisualStudio) and
> [Rider plugin](https://github.com/reqnroll/Reqnroll.Rider) they are intended to replace.

## Installation

| IDE | Supported versions | Get it |
|---|---|---|
| Visual Studio | 2022, 2026 | [Visual Studio Marketplace](https://marketplace.visualstudio.com/items?itemName=Reqnroll.reqnroll-ide-support-vs) |
| VS Code | 1.96 or later | [VS Code Marketplace](https://marketplace.visualstudio.com/items?itemName=Reqnroll.reqnroll-ide-support-vscode) |
| Rider | 2026.3 | [JetBrains Marketplace](https://plugins.jetbrains.com/plugin/35337-reqnroll-extension-preview-) |

See the [installation guide](https://docs.reqnroll.net/latest/ide-support/installation/index.html).

## Useful links

* [IDE support documentation](https://docs.reqnroll.net/latest/ide-support/)
* [Reqnroll website](https://reqnroll.net/)
* [Release notes](CHANGELOG.md)
* [Report an issue](https://github.com/reqnroll/Reqnroll.IdeSupport/issues)

## Security: opening untrusted projects

To find step definitions, the extensions load your compiled test assembly in a separate process
that is **not sandboxed**. This starts when a project loads, without a build or test run, so a
malicious assembly can run code with your permissions. Don't open repositories you don't trust
with the extension enabled. VS Code's Restricted Mode keeps it off. Details:
[#251](https://github.com/reqnroll/Reqnroll.IdeSupport/issues/251).

## Privacy

The extensions send anonymous usage data. [PRIVACY.md](PRIVACY.md) explains what is collected and
how to turn it off.

## Contributing

All contributors are welcome! See the [contribution guidelines](CONTRIBUTING.md).

## License

[BSD 3-Clause](LICENSE.txt). Copyright (c) 2026 Reqnroll.
