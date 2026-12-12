"""Match settings translations to the WinUI PRI in the actual Release build."""

import argparse
import hashlib
import json
import re
import xml.etree.ElementTree as ET
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2] / "windows/Skybridge.WinClient"
LANGUAGES = ("en-US", "ja", "zh-Hans")
# Use the actual product keys, including the x:Uid property path.
STATES = (
    "SettingsGeoAllowed",
    "SettingsGeoDenied",
    "SettingsGeoUnspecified",
    "SettingsStatusUnknown",
    "SettingsStatusReadError",
    "SettingsCacheMeasured",
    "FileTransferHistoryEmpty/Text",
    "FileTransferHistoryCleared",
)


def translations():
    views = (ROOT / "Settings").glob("*.xaml.cs")
    keys = set(STATES) | {"SettingsGeneralLanguageRowLabel/Text"}
    for view in views:
        content = view.read_text(encoding="utf-8-sig")
        keys.update(re.findall(r'"(Settings[A-Za-z0-9]+(?:/Text|/Content)?)"', content))
    result = {}
    for language in LANGUAGES:
        source = ROOT / "Strings" / language / "Resources.resw"
        items = ET.parse(source).findall("data")
        lookup = {row.attrib["name"]: row.findtext("value") for row in items}
        if len(items) != len(lookup):
            raise ValueError(f"Duplicate resource keys in {language}")
        for key in sorted(keys):
            value = lookup[key.replace("/", ".")]
            if not value or not value.strip():
                raise ValueError(f"Empty {key} in {language}")
            result.setdefault(key, {})[language] = value
    for key, values in result.items():
        placeholders = {
            tuple(sorted(re.findall(r"\{[0-9]+(?:\:[^}]+)?\}", v)))
            for v in values.values()
        }
        if len(placeholders) != 1:
            raise ValueError(f"Inconsistent placeholders for {key}")
        if key in STATES and len(set(values.values())) != len(LANGUAGES):
            raise ValueError(f"Untranslated state {key}")
    return result


def tag(element):
    return element.tag.rsplit("}", 1)[-1]


def verify_dump(path, expected):
    observed = {}
    for resource in ET.parse(path).iter():
        if tag(resource) != "NamedResource":
            continue
        uri = resource.get("uri", resource.get("name", ""))
        key = uri.split("/Resources/")[-1]
        if key not in expected:
            continue
        for candidate in resource:
            if tag(candidate) != "Candidate":
                continue
            qualifiers = {
                item.get("name", "").lower(): item.get("value")
                for item in candidate.iter()
                if tag(item) == "Qualifier"
            }
            language = qualifiers.get("language")
            if not language:
                raise ValueError(
                    f"Missing language qualifier in {key}: {candidate.attrib}"
                )
            locale = next(
                (v for v in LANGUAGES if v.casefold() == language.casefold()), None
            )
            values = [item.text for item in candidate if tag(item) == "Value"]
            if (
                not locale
                or values != [expected[key][locale]]
                or (key, locale) in observed
            ):
                raise ValueError(
                    f"Wrong or duplicate compiled value for {key} in {language}"
                )
            observed[key, locale] = values[0]
    missing = [
        (k, lang) for k in expected for lang in LANGUAGES if (k, lang) not in observed
    ]
    if missing:
        raise ValueError(
            f"Missing {len(missing)} compiled values, including {missing[:3]}"
        )
    return len(observed)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--compiled", nargs=4, metavar=("PRI", "DUMP", "COMMIT", "REPORT")
    )
    args = parser.parse_args()
    data = translations()
    if args.compiled:
        pri, dump, commit, report = args.compiled
        count = verify_dump(dump, data)
        result = {
            "schema": 1,
            "commit": commit,
            "priSHA256": hashlib.sha256(Path(pri).read_bytes()).hexdigest(),
            "verified": count,
            "stateKeys": list(STATES),
            "values": data,
        }
        Path(report).write_text(
            json.dumps(result, ensure_ascii=False, indent=2) + "\n", encoding="utf-8"
        )
        print(f"Verified {count} compiled settings translations in the Release PRI")
    else:
        print(
            f"Checked {len(data)} dynamic settings keys in each of {len(LANGUAGES)} languages"
        )


if __name__ == "__main__":
    main()
