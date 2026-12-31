"""Validate the unpublished WinGet candidate against Microsoft's pinned schema and actual MSI bytes."""
import hashlib
import sys
import urllib.request
from pathlib import Path
import json

import jsonschema
import yaml

revision = '3cd30920bb9b603bf350f92ec8578a9be9d68543'
url = f'https://raw.githubusercontent.com/microsoft/winget-cli/{revision}/schemas/JSON/manifests/v1.9.0/manifest.singleton.1.9.0.json'
with urllib.request.urlopen(url, timeout=30) as response:
    schema = json.load(response)

upgrade_codes = {}
products = set()
for folder in sys.argv[1:]:
    root = Path(folder)
    candidate = yaml.safe_load((root / 'CompN3rd.PiWebWindows.yaml').read_text(encoding='utf-8'))
    jsonschema.validate(candidate, schema)
    entries = candidate['Installers']
    assert sorted(i['Scope'] for i in entries) == ['machine', 'user']
    for entry in entries:
        scope = entry['Scope']
        package = root / f'PiWebWindows-{scope}.msi'
        assert entry['InstallerUrl'].endswith(f"/v{candidate['PackageVersion']}/{package.name}")
        assert entry['InstallerSha256'].lower() == hashlib.sha256(package.read_bytes()).hexdigest()
        assert entry['ProductCode'] not in products
        products.add(entry['ProductCode'])
        upgrade = entry['AppsAndFeaturesEntries'][0]['UpgradeCode']
        assert upgrade_codes.setdefault(scope, upgrade) == upgrade
    assert len(set(upgrade_codes.values())) == 2
    print(f'{root}: manifest schema, hashes and upgrade identities verified')
