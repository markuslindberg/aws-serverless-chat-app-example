import { existsSync, globSync, readFileSync } from 'node:fs';
import { dirname, extname, resolve } from 'node:path';

function* outsideFences(markdown) {
  let fence;
  for (const line of markdown.split(/\r?\n/)) {
    const marker = /^ {0,3}(`{3,}|~{3,})(.*)$/.exec(line);
    if (fence) {
      if (marker && marker[1][0] === fence[0] && marker[1].length >= fence.length && !marker[2].trim()) {
        fence = undefined;
      }
    } else if (marker) {
      fence = marker[1];
    } else {
      yield line;
    }
  }
}

function headingIds(markdown) {
  const ids = new Set();
  for (const line of outsideFences(markdown)) {
    const heading = /^ {0,3}#{1,6}\s+(.+)$/.exec(line)?.[1];
    if (!heading) continue;

    const base = heading.trim().replace(/\s+#+$/, '').replace(/\[([^\]]+)\]\([^)]+\)/g, '$1')
      .replace(/<[^>]+>/g, '').toLowerCase().replace(/[^\p{L}\p{N}\p{M}\s_-]/gu, '')
      .replace(/\s/g, '-');
    let id = base;
    for (let suffix = 1; ids.has(id); suffix++) id = `${base}-${suffix}`;
    ids.add(id);
  }
  return ids;
}

export function checkLinks(root = process.cwd()) {
  const headings = new Map();
  for (const file of globSync(['*.md', 'docs/**/*.md'], { cwd: root })) {
    const path = resolve(root, file);
    const markdown = readFileSync(path, 'utf8');
    for (const line of outsideFences(markdown)) {
      for (const [, href] of line.matchAll(/\]\(([^)\s]+)\)/g)) {
        if (/^https?:/.test(href)) {
          new URL(href);
          continue;
        }

        const [relative, encodedFragment] = href.split('#', 2);
        const target = relative ? resolve(dirname(path), decodeURIComponent(relative)) : path;
        if (!existsSync(target)) throw new Error(`Broken link in ${file}: ${href}`);
        if (encodedFragment && extname(target).toLowerCase() === '.md') {
          const ids = headings.get(target) ?? headingIds(readFileSync(target, 'utf8'));
          headings.set(target, ids);
          if (!ids.has(decodeURIComponent(encodedFragment))) {
            throw new Error(`Missing heading in ${file}: ${href}`);
          }
        }
      }
    }
  }
}

if (import.meta.main) checkLinks();
