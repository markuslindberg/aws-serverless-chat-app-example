import { existsSync, globSync, readFileSync } from 'node:fs';
import { dirname, resolve } from 'node:path';

for (const file of globSync(['*.md', 'docs/**/*.md'])) {
  const markdown = readFileSync(file, 'utf8');
  for (const [, href] of markdown.matchAll(/\]\(([^)\s]+)\)/g)) {
    if (/^https?:/.test(href)) {
      new URL(href);
    } else if (!existsSync(resolve(dirname(file), decodeURIComponent(href.split('#')[0])))) {
      throw new Error(`Broken link in ${file}: ${href}`);
    }
  }
}
