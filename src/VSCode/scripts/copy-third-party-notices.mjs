// copy-third-party-notices.mjs — copies the repository's THIRD-PARTY-NOTICES.txt into the extension
// folder, so that `vsce package` puts it in the .vsix (it packages only files under src/VSCode).
// Runs as part of vscode:prepublish; the copy is gitignored. The file lists the licences of the npm
// packages esbuild bundles into out/extension.js and of the bundled LSP server and its .NET runtime.

import { copyFileSync } from 'node:fs';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const extensionDir = join(dirname(fileURLToPath(import.meta.url)), '..');
copyFileSync(join(extensionDir, '..', '..', 'THIRD-PARTY-NOTICES.txt'), join(extensionDir, 'THIRD-PARTY-NOTICES.txt'));
