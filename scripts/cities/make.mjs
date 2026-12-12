// Makes the app's list of cities for the location of sunrise and sunset (Issue #652): the cities with more than 15,000
// people and the capitals, from GeoNames (https://www.geonames.org, CC BY 4.0), with its English and Swedish names, its
// names in its country's own languages (so "København" finds Copenhagen), its region and country, its coordinates and
// its time zone. Parts of a city (GeoNames' PPLX, such as "Zürich (Kreis 11)") are left out: the city itself is on the
// list. Needs Node 20 or later and `unzip`. Run from the repository root:
//
//   node scripts/cities/make.mjs
//
// It downloads about 210 MB into a temporary folder and writes Contactor.Web/Features/Location/cities.tsv.gz. The same
// GeoNames files always give the same bytes, so a run with nothing new changes nothing. The quarterly workflow
// (.github/workflows/cities.yml) runs it and opens a pull request when the list changed.
//
// The file has one line per country and one per city, tab-separated, sorted by GeoNames id:
//   C  code  English name  Swedish name (empty: the same)
//   P  id  English name  Swedish name (empty: the same)  other names, "|"-separated  region  country code
//      latitude  longitude  time zone  population
import { spawn } from 'node:child_process';
import { createReadStream, createWriteStream, mkdtempSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { createInterface } from 'node:readline';
import { Readable } from 'node:stream';
import { pipeline } from 'node:stream/promises';
import { gzipSync } from 'node:zlib';

const source = 'https://download.geonames.org/export/dump/';
const out = 'Contactor.Web/Features/Location/cities.tsv.gz';
const languages = ['en', 'sv'];
const work = mkdtempSync(join(tmpdir(), 'contactor-cities-'));

try {
    for (const file of ['cities15000.zip', 'countryInfo.txt', 'admin1CodesASCII.txt', 'alternateNamesV2.zip']) {
        console.log(`Downloading ${file}`);
        const response = await fetch(source + file);
        if (!response.ok) {
            throw new Error(`${file}: HTTP ${response.status}`);
        }

        await pipeline(Readable.fromWeb(response.body), createWriteStream(join(work, file)));
    }

    // Countries: code → GeoNames id and English name.
    const countries = new Map();
    for await (const line of lines('countryInfo.txt')) {
        if (line.startsWith('#') || line === '') {
            continue;
        }

        const c = line.split('\t');
        // Languages: "da-DK,en,fo,de-DE" → da, en, fo, de.
        countries.set(c[0], { id: c[16], en: c[4], languages: new Set((c[15] ?? '').split(',').map(l => l.split('-')[0]).filter(l => l !== '')) });
    }

    // Regions: "SE.26" → name.
    const regions = new Map();
    for await (const line of lines('admin1CodesASCII.txt')) {
        const r = line.split('\t');
        if (r.length >= 2) {
            regions.set(r[0], r[1]);
        }
    }

    const cities = new Map();
    for await (const line of lines('cities15000.zip', 'cities15000.txt')) {
        const c = line.split('\t');
        if (c.length < 19 || c[7] === 'PPLX') {
            continue;
        }

        cities.set(c[0], {
            id: Number(c[0]), name: c[1], ascii: c[2], lat: c[4], lon: c[5], country: c[8],
            region: regions.get(`${c[8]}.${c[10]}`) ?? '', population: Number(c[14]), zone: c[17],
        });
    }

    // Names in the app's languages, for the cities and the countries, and a city's names in its country's own languages,
    // to search by. A preferred name wins; historic and colloquial names are left out.
    const wanted = new Set([...cities.keys(), ...[...countries.values()].map(c => c.id)]);
    const names = new Map();
    for await (const line of lines('alternateNamesV2.zip', 'alternateNamesV2.txt')) {
        const a = line.split('\t');
        if (!wanted.has(a[1]) || a[6] === '1' || a[7] === '1') {
            continue;
        }

        const own = !languages.includes(a[2]);
        if (own && !(cities.has(a[1]) && countries.get(cities.get(a[1]).country)?.languages.has(a[2]))) {
            continue;
        }

        const entry = names.get(a[1]) ?? { en: [], sv: [], local: [], preferred: {} };
        if (own) {
            entry.local.push(a[3]);
            names.set(a[1], entry);
            continue;
        }

        entry[a[2]].push(a[3]);
        if (a[4] === '1' && entry.preferred[a[2]] === undefined) {
            entry.preferred[a[2]] = a[3];
        }

        names.set(a[1], entry);
    }

    const nameIn = (id, language, fallback) => {
        const entry = names.get(id);
        return entry?.preferred[language] ?? entry?.[language][0] ?? fallback;
    };

    const rows = [];
    for (const [code, country] of [...countries].sort(([a], [b]) => a.localeCompare(b))) {
        const en = nameIn(country.id, 'en', country.en);
        const sv = nameIn(country.id, 'sv', en);
        rows.push(['C', code, en, sv === en ? '' : sv].join('\t'));
    }

    for (const city of [...cities.values()].sort((a, b) => a.id - b.id)) {
        const id = String(city.id);
        const en = nameIn(id, 'en', city.name);
        const sv = nameIn(id, 'sv', en);
        const entry = names.get(id);
        const others = [...new Set([city.name, city.ascii, ...(entry?.en ?? []), ...(entry?.sv ?? []), ...(entry?.local ?? [])])]
            .filter(n => n !== en && n !== sv && n !== '' && !n.includes('|') && !n.includes('\t'))
            .sort();
        rows.push(['P', id, en, sv === en ? '' : sv, others.join('|'), city.region, city.country, city.lat, city.lon, city.zone, city.population].join('\t'));
    }

    // gzip writes no time or name into its header here, so the bytes depend on the list alone.
    writeFileSync(out, gzipSync(Buffer.from(rows.join('\n') + '\n', 'utf8'), { level: 9 }));
    console.log(`Wrote ${out}: ${countries.size} countries, ${cities.size} cities`);
} finally {
    rmSync(work, { recursive: true, force: true });
}

// The lines of a downloaded file, or of one file inside a downloaded zip.
function lines(file, inZip) {
    const input = inZip
        ? spawn('unzip', ['-p', join(work, file), inZip], { stdio: ['ignore', 'pipe', 'inherit'] }).stdout
        : createReadStream(join(work, file));
    return createInterface({ input, crlfDelay: Infinity });
}
