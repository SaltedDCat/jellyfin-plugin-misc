import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __filename = fileURLToPath(import.meta.url);
const __dirname = path.dirname(__filename);
const pluginRoot = path.resolve(__dirname, '..');

function parseArgs(argv) {
    let version = '';
    let outPath = path.join(pluginRoot, 'src', 'multi-source-web.js');
    const copyTo = [];

    for (let i = 0; i < argv.length; i++) {
        const arg = argv[i];
        if (arg === '--version' && i + 1 < argv.length) {
            version = argv[++i].trim();
        } else if (arg === '--out' && i + 1 < argv.length) {
            outPath = path.resolve(argv[++i]);
        } else if (arg === '--copy-to' && i + 1 < argv.length) {
            copyTo.push(path.resolve(argv[++i]));
        } else {
            throw new Error(`Unknown or incomplete argument: ${arg}`);
        }
    }

    if (!version) {
        // Web-only releases can advance independently of the backend package.
        const versions = ['VERSION', 'web/VERSION'].map(file => fs.readFileSync(path.join(pluginRoot, file), 'utf8').trim());
        version = versions.sort((a, b) => a.localeCompare(b, 'en', { numeric: true })).pop();
    }

    return { version, outPath, copyTo };
}

function minifyCss(css) {
    return css
        .replace(/\/\*[\s\S]*?\*\//g, '')
        .replace(/\s+/g, ' ')
        .replace(/\s*([{}:;,>~])\s*/g, '$1')
        .replace(/;}/g, '}')
        .trim();
}

function writeFileEnsuringDir(filePath, content) {
    fs.mkdirSync(path.dirname(filePath), { recursive: true });
    fs.writeFileSync(filePath, content, 'utf8');
}

const { version, outPath, copyTo } = parseArgs(process.argv.slice(2));
const jsTemplatePath = path.join(pluginRoot, 'web', 'multi-source-web.js');
const cssPath = path.join(pluginRoot, 'web', 'multi-source-web.css');

const jsTemplate = fs.readFileSync(jsTemplatePath, 'utf8');
const rawCss = fs.readFileSync(cssPath, 'utf8');
const compactCss = minifyCss(rawCss);

if (!jsTemplate.includes('__MS_INLINE_CSS__')) {
    throw new Error('Template missing __MS_INLINE_CSS__ placeholder');
}
if (!jsTemplate.includes('__MS_WEB_VERSION__')) {
    throw new Error('Template missing __MS_WEB_VERSION__ placeholder');
}

const banner = `/*! @multi-source-web-version: ${version} */\n`;
const compiled = banner + jsTemplate
    .replaceAll('__MS_INLINE_CSS__', () => JSON.stringify(compactCss))
    .replaceAll('__MS_WEB_VERSION__', () => JSON.stringify(version));

writeFileEnsuringDir(outPath, compiled);
console.log(`Built ${outPath} (version ${version}, css ${compactCss.length}B, total ${compiled.length}B)`);

for (const dest of copyTo) {
    writeFileEnsuringDir(dest, compiled);
    console.log(`Copied to ${dest}`);
}
