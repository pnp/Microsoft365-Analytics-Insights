import { readFileSync } from 'node:fs';
import { isDeepStrictEqual } from 'node:util';

const [committedPath, compiledPath] = process.argv.slice(2);
const readTemplate = path => JSON.parse(readFileSync(path, 'utf8'));

if (!isDeepStrictEqual(readTemplate(committedPath), readTemplate(compiledPath))) {
  console.error('azuredeploy.json does not match main.bicep and resources.bicep. Regenerate it with the pinned Bicep version.');
  process.exitCode = 1;
}
