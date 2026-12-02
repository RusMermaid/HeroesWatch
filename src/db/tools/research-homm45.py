"""Reproduce the factual IV/V source extraction in a private work directory.

Requires pypdf. The printed work directory contains the source PDF and extracted
data. Keep those files outside the repository and remove the directory after use.
"""

import argparse
import concurrent.futures
import html
import json
from pathlib import Path
import re
import tempfile
from urllib.parse import urlsplit
from urllib.request import HTTPRedirectHandler, build_opener

from research_homm45_inputs import H4_BUILDING_COUNTS, MANUAL_URL, open_manual


class ResearchRedirects(HTTPRedirectHandler):
    def redirect_request(self, request, fp, code, message, headers, new_url):
        current = urlsplit(request.full_url)
        target = urlsplit(new_url)
        if (target.scheme != 'https' or target.username or target.password
                or target.port not in (None, 443)
                or not target.hostname
                or target.hostname.removeprefix('www.') != current.hostname.removeprefix('www.')):
            raise ValueError('Research source redirected outside its HTTPS host')
        return super().redirect_request(request, fp, code, message, headers, new_url)


def download(url, max_bytes):
    with build_opener(ResearchRedirects).open(url, timeout=30) as response:
        contents = response.read(max_bytes + 1)
    if len(contents) > max_bytes:
        raise ValueError('Research source exceeded its size limit')
    return contents


def extract_manual(reader):
    buildings = []
    heroes = []
    dwellings = []
    faction = None
    for page_num in range(11, 70):
        page = reader.pages[page_num - 1]
        text = page.extract_text()
        bold_names = []
        page.extract_text(visitor_text=lambda t,cm,tm,f,s: bold_names.append(t.strip()) if f and 'Bold' in f.get('/BaseFont','') else None)
        match = re.search(r'(Academy|Dungeon|Fortress|Haven|Inferno|Necropolis|Stronghold|Sylvan) Heroes', text)
        if match:
            faction = match[1]
        for match in re.finditer(r'^([A-Za-z][A-Za-z \'-]+) - ([^\n]+)$', text, re.M):
            if match[1] not in bold_names:
                continue
            heroes.append({'name': match[1], 'specialty': match[2], 'faction': faction,
                           'campaign': 'Heroes - Campaign' in text, 'page': page_num})
    for page_num in range(211, 243):
        chunks = []
        reader.pages[page_num - 1].extract_text(visitor_text=lambda t,cm,tm,f,s: chunks.append((t, f.get('/BaseFont', '') if f else '', s)))
        for index, (text, font, size) in enumerate(chunks):
            text = text.strip()
            match = re.match(r'(Academy|Dungeon|Fortress|Haven|Inferno|Necropolis|Stronghold|Sylvan) Buildings', text)
            if match:
                faction = match[1]
            if 'Bold' in font and size == 8 and text and re.match('[A-Za-z]', text) and text not in ['Cost:', 'Requires:']:
                tail = ''.join(t + '\n' for t,_,_ in chunks[index+1:index+40])
                next_title = next((i for i, (t,f,s) in enumerate(chunks[index+1:]) if 'Bold' in f and s == 8 and re.match('[A-Za-z]',t.strip()) and t.strip() not in ['Cost:','Requires:']), None)
                if next_title is not None:
                    tail = ''.join(t + '\n' for t,_,_ in chunks[index+1:index+1+next_title])
                level = re.search(r'Town Level (\d+)', tail)
                dwelling = re.search(r'Dwelling Level (\d+)', tail)
                buildings.append({'name': text, 'faction': faction, 'page': page_num,
                                  'townLevel': int(level[1]) if level else None,
                                  'dwellingTier': int(dwelling[1]) if dwelling else None,
                                  'grail': 'Grail Structure' in tail})
    for page_num in [266,267,268]:
        chunks = []
        reader.pages[page_num - 1].extract_text(visitor_text=lambda t,cm,tm,f,s: chunks.append((t, f.get('/BaseFont', '') if f else '', s)))
        for text,font,size in chunks:
            if text == 'Mines':
                break
            if 'Bold' in font and size == 8 and text.strip():
                dwellings.append(text.strip().rstrip('.'))
    return {'heroes': heroes, 'buildings': buildings, 'dwellings': dwellings}


def fetch_h4(kind):
    url = 'https://www.ringofsaturn.com/games/heroes4/buildings_' + kind + '.shtml'
    source = download(url, 2 * 1024**2).decode()
    rows = []
    section = 'Standard Buildings'
    for match in re.finditer(r'<h3>(.*?)</h3>|<table class="building">(.*?)</table>', source, re.S):
        if match[1]:
            section = match[1]
        else:
            body = match[2]
            heading = re.search(r'<b>(.*?)</b>', body, re.S)
            if not heading or not heading[1].strip():
                raise ValueError(f'Missing Heroes IV building name for {kind}')
            title = html.unescape(heading[1]).strip()
            rows.append({'name': title, 'section': section, 'choice': 'prevents the construction' in body})
    if len(rows) != H4_BUILDING_COUNTS[kind]:
        raise ValueError(f'Unexpected Heroes IV building count for {kind}')
    return kind, rows


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--manual', type=Path, help='Use an existing copy of the verified Heroes V manual')
    args = parser.parse_args()
    manual = args.manual.read_bytes() if args.manual else download(MANUAL_URL, 128 * 1024**2)
    h5 = extract_manual(open_manual(manual))
    with concurrent.futures.ThreadPoolExecutor() as executor:
        h4 = dict(executor.map(fetch_h4, H4_BUILDING_COUNTS))
    cache = Path(tempfile.mkdtemp(prefix='heroeswatch-homm45-')).resolve()
    (cache / 'homm5.pdf').write_bytes(manual)
    (cache / 'h5-extracted.json').write_text(json.dumps(h5, indent=2), encoding='utf-8')
    (cache / 'h4-buildings.json').write_text(json.dumps(h4, indent=2), encoding='utf-8')
    print(json.dumps({
        'cache': str(cache),
        'h5': {kind: len(entries) for kind, entries in h5.items()},
        'h4Buildings': {faction: len(entries) for faction, entries in h4.items()},
    }))


if __name__ == '__main__':
    main()
