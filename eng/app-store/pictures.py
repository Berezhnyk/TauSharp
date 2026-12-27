#!/usr/bin/env python3
"""Replaces the pictures of the version in preparation in App Store Connect.

Usage: APPLE_KEY_ID=... APPLE_ISSUER_ID=... APPLE_KEY=<text of the .p8 file> eng/app-store/pictures.py <folder with store-*.png>
Needs only Python and openssl.
"""
import base64
import hashlib
import json
import os
import pathlib
import subprocess
import sys
import tempfile
import time
import urllib.error
import urllib.request

API = "https://api.appstoreconnect.apple.com/v1"
BUNDLE = "com.berezhnyk.tausharp"
LOCALE = "en-US"
# The 6.9-inch iPhone counts as the 6.7-inch one in the API.
SETS = {"APP_IPHONE_67": "store-iphone-[0-9]-*.png", "APP_IPAD_PRO_3GEN_129": "store-ipad-[0-9]-*.png"}


def encode(data):
    return base64.urlsafe_b64encode(data).rstrip(b"=")


def token():
    header = {"alg": "ES256", "kid": os.environ["APPLE_KEY_ID"], "typ": "JWT"}
    now = int(time.time())
    claims = {"iss": os.environ["APPLE_ISSUER_ID"], "iat": now, "exp": now + 1000, "aud": "appstoreconnect-v1"}
    text = encode(json.dumps(header).encode()) + b"." + encode(json.dumps(claims).encode())
    with tempfile.TemporaryDirectory() as folder:
        key = pathlib.Path(folder, "key.p8")
        key.touch(mode=0o600)
        key.write_text(os.environ["APPLE_KEY"].strip() + "\n")
        signature = subprocess.run(["openssl", "dgst", "-sha256", "-sign", key], input=text, capture_output=True, check=True).stdout
    return (text + b"." + encode(raw(signature))).decode()


def raw(der):
    """openssl writes the two numbers of the signature as ASN.1, and a token wants 32 bytes for each."""
    numbers, at = b"", 2
    for _ in range(2):
        length = der[at + 1]
        numbers += der[at + 2:at + 2 + length].lstrip(b"\0").rjust(32, b"\0")
        at += 2 + length
    return numbers


def call(method, path, body=None):
    request = urllib.request.Request(API + path, method=method, data=json.dumps(body).encode() if body else None,
                                     headers={"Authorization": "Bearer " + TOKEN, "Content-Type": "application/json"})
    try:
        with urllib.request.urlopen(request) as answer:
            text = answer.read()
    except urllib.error.HTTPError as error:
        sys.exit(f"{method} {path}: {error.code} {error.read().decode()}")
    return json.loads(text) if text else None


def create(kind, attributes, relation, related_kind, related):
    return call("POST", "/" + kind, {"data": {"type": kind, "attributes": attributes,
                "relationships": {relation: {"data": {"type": related_kind, "id": related}}}}})["data"]


def upload(picture, group):
    data = picture.read_bytes()
    shot = create("appScreenshots", {"fileName": picture.name, "fileSize": len(data)}, "appScreenshotSet", "appScreenshotSets", group)
    for part in shot["attributes"]["uploadOperations"]:
        headers = {header["name"]: header["value"] for header in part["requestHeaders"]}
        body = data[part["offset"]:part["offset"] + part["length"]]
        urllib.request.urlopen(urllib.request.Request(part["url"], method=part["method"], data=body, headers=headers)).close()
    call("PATCH", "/appScreenshots/" + shot["id"], {"data": {"type": "appScreenshots", "id": shot["id"],
         "attributes": {"uploaded": True, "sourceFileChecksum": hashlib.md5(data).hexdigest()}}})
    return shot["id"]


def wait(picture, shot):
    for _ in range(60):
        state = call("GET", "/appScreenshots/" + shot)["data"]["attributes"]["assetDeliveryState"]
        if state["state"] == "COMPLETE":
            print("Uploaded", picture.name)
            return
        if state["state"] == "FAILED":
            sys.exit(f"Apple refused {picture.name}: {state['errors']}")
        time.sleep(5)
    sys.exit(f"Apple is still working on {picture.name}")


def main(folder):
    pictures = {kind: sorted(pathlib.Path(folder).glob(pattern)) for kind, pattern in SETS.items()}
    if not all(pictures.values()):
        sys.exit("No pictures in " + folder)
    app = call("GET", "/apps?filter[bundleId]=" + BUNDLE)["data"][0]["id"]
    versions = call("GET", f"/apps/{app}/appStoreVersions?filter[platform]=IOS&filter[appStoreState]=PREPARE_FOR_SUBMISSION")["data"]
    if not versions:
        sys.exit("No version is in preparation")
    texts = call("GET", f"/appStoreVersions/{versions[0]['id']}/appStoreVersionLocalizations")["data"]
    text = next(item["id"] for item in texts if item["attributes"]["locale"] == LOCALE)
    groups = {item["attributes"]["screenshotDisplayType"]: item["id"]
              for item in call("GET", f"/appStoreVersionLocalizations/{text}/appScreenshotSets")["data"]}
    for kind, files in pictures.items():
        group = groups.get(kind) or create("appScreenshotSets", {"screenshotDisplayType": kind}, "appStoreVersionLocalization",
                                           "appStoreVersionLocalizations", text)["id"]
        for old in call("GET", f"/appScreenshotSets/{group}/appScreenshots")["data"]:
            call("DELETE", "/appScreenshots/" + old["id"])
        for picture, shot in [(picture, upload(picture, group)) for picture in files]:
            wait(picture, shot)


if __name__ == "__main__":
    TOKEN = token()
    main(sys.argv[1])
