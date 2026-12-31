# Verify Community Edition downloads

For everyday use choose Stable. Preview is experimental and can include unpublished changes. Check the terms supplied with the release before downloading. A Preview is available only after explicit publication. [Stable source and release notes](https://github.com/lmsowner/linuxmadesanerelease/releases/latest) correspond to the Stable version, not to a later Preview.

Use the [signed installer or update helper](INSTALL.md) for installation. These commands are for independent verification on Linux with Bash, OpenSSL, curl and jq. First obtain a trusted public key for the chosen channel using the [key setup instructions](INSTALL.md). Work in a new private directory. Set VERSION to the exact release you expect, without the v tag prefix. Never accept a lower version or reuse a previously observed older manifest sequence.

```bash
set -euo pipefail
umask 077
channel=stable
rid=linux-x64
key="/etc/linuxmadesane/release-keys/$channel/release.pem"
base=https://www.linuxmadesane.com/releases/community
read -r -p 'Expected version: ' version
mkdir signed-download
cd signed-download
curl -fsS "$base/$channel.json" -o manifest.json
curl -fsS "$base/$channel.json.sig" -o manifest.sig
openssl dgst -sha256 -verify "$key" -signature manifest.sig manifest.json
jq -e --arg v "$version" --arg c "$channel" '
  .product == "Linux Made Sane" and .edition == "CE" and .schemaVersion == 1
  and .version == $v and .channel == $c and .databaseSchemaVersion == 1
  and (.version | test(if $c == "stable" then "^[0-9]+[.][0-9]+[.][0-9]+$"
    else "^[0-9]+[.][0-9]+[.][0-9]+-(preview|rc)[.][0-9]+$" end))
' manifest.json
file="lms-ce-$version-$rid.tar.gz"
url="$base/$version/$file"
asset=$(jq -ce --arg r "$rid" --arg u "$url" '
  [.artifacts[] | select(.runtimeIdentifier == $r and .url == $u)]
  | select(length == 1) | .[0]' manifest.json)
curl -fsS "$url" -o "$file"
curl -fsS "$url.sig" -o "$file.sig"
openssl dgst -sha256 -verify "$key" -signature "$file.sig" "$file"
test "$(stat -c %s "$file")" = "$(jq -er .size <<<"$asset")"
test "$(sha256sum "$file" | cut -d' ' -f1)" = "$(jq -er .sha256 <<<"$asset")"
```

For ARM64 set rid to linux-arm64. For Preview set channel to preview and use its separate key. Both signatures must verify and the size and digest must match. The detached signatures cover the original bytes. Formatting the JSON before verification changes those bytes. A digest alone does not authenticate an update.

Stop if anything fails. Never install from an unexpected origin, use a Preview key for Stable, extract an unverified archive or substitute a legacy installer. See [security reporting](../SECURITY.md).
