"""Verify local handoffs for the Heroes IV/V research commands."""

import argparse
import hashlib
import json
import os
import stat
from io import BytesIO
from pathlib import Path


MANUAL_URL = 'https://h5.heroes.net.pl/uploaded/download/other/Heroes5-Manual-en-3-1.pdf'
# Recorded for this edition in data/touchups-prerequisites.sources.md.
MANUAL_SHA256 = '7cdd706b9b3e5634a3015e8704c818a92a7127b3f743f7066b8a6295104fd678'
# Counts recorded in data/homm4-catalog.sources.md.
H4_BUILDING_COUNTS = {'life': 30, 'order': 29, 'death': 29, 'chaos': 30, 'nature': 30, 'might': 24}
H5_FACTIONS = {'Academy', 'Dungeon', 'Fortress', 'Haven', 'Inferno', 'Necropolis', 'Stronghold', 'Sylvan'}


def cache_argument(description):
    parser = argparse.ArgumentParser(description=description)
    parser.add_argument('--cache', required=True, type=Path, help='Work directory printed by research-homm45.py')
    cache = parser.parse_args().cache
    try:
        info = cache.lstat()
    except OSError as error:
        parser.error(f'Cannot open the research work directory: {error.strerror}')
    if not stat.S_ISDIR(info.st_mode) or is_reparse_point(info):
        parser.error('The research work directory must be a real directory')
    if hasattr(os, 'getuid') and (info.st_uid != os.getuid() or info.st_mode & 0o077):
        parser.error('The research work directory must be private and owned by the current user')
    return cache.resolve(strict=True)


def is_reparse_point(info):
    return getattr(info, 'st_file_attributes', 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT


def cache_file(cache, name):
    path = cache / name
    info = path.lstat()
    if not stat.S_ISREG(info.st_mode) or is_reparse_point(info):
        raise ValueError(f'{name} must be a regular file in the research work directory')
    return path


def open_manual(contents):
    if not contents.startswith(b'%PDF-') or hashlib.sha256(contents).hexdigest() != MANUAL_SHA256:
        raise ValueError('The Heroes V manual does not match the recorded 3.1 English PDF')
    from pypdf import PdfReader

    return PdfReader(BytesIO(contents))


def read_h4_buildings(cache):
    data = json.loads(cache_file(cache, 'h4-buildings.json').read_text(encoding='utf-8'))
    if not isinstance(data, dict) or data.keys() != H4_BUILDING_COUNTS.keys():
        raise ValueError('Expected all six Heroes IV building lists')
    for faction, items in data.items():
        if not isinstance(items, list) or len(items) != H4_BUILDING_COUNTS[faction]:
            raise ValueError(f'Unexpected Heroes IV building count for {faction}')
        for item in items:
            if not (isinstance(item, dict)
                    and item.keys() == {'name', 'section', 'choice'}
                    and isinstance(item['name'], str) and item['name'].strip()
                    and isinstance(item['section'], str) and item['section'].strip()
                    and type(item['choice']) is bool):
                raise ValueError(f'Invalid Heroes IV building entry for {faction}')
    return data


def read_h5_extracted(cache):
    data = json.loads(cache_file(cache, 'h5-extracted.json').read_text(encoding='utf-8'))
    if not isinstance(data, dict) or data.keys() != {'heroes', 'buildings', 'dwellings'}:
        raise ValueError('Expected Heroes V heroes, buildings and dwellings')
    if any(not isinstance(items, list) or not items for items in data.values()):
        raise ValueError('Expected nonempty Heroes V extraction lists')
    for kind, first_page, last_page in [('heroes', 11, 69), ('buildings', 211, 242)]:
        for item in data[kind]:
            if not (isinstance(item, dict)
                    and isinstance(item.get('name'), str) and item['name'].strip()
                    and isinstance(item.get('faction'), str) and item['faction'] in H5_FACTIONS
                    and type(item.get('page')) is int and first_page <= item['page'] <= last_page):
                raise ValueError(f'Invalid Heroes V {kind} entry')
            if kind == 'heroes':
                if not (isinstance(item.get('specialty'), str) and type(item.get('campaign')) is bool):
                    raise ValueError('Invalid Heroes V hero specialty or campaign flag')
            elif not (type(item.get('grail')) is bool
                      and all(field in item and (item[field] is None or type(item[field]) is int)
                              for field in ('townLevel', 'dwellingTier'))):
                raise ValueError('Invalid Heroes V building level or Grail flag')
    if any(not isinstance(name, str) or not name.strip() for name in data['dwellings']):
        raise ValueError('Invalid Heroes V dwelling name')
    return data
