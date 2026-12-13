"""Recreate the pinned .NET 10 source archive using only Git objects and the
upstream license. Run with a local upstream Git clone and a new output path.
"""

import argparse
import hashlib
import subprocess
import zipfile
from pathlib import Path

REVISION = "4c9b48c211cbeae457d9390c174aa281a529e3b2"
CHANNEL = "net/ICE/RtpIceChannel.cs"
CHANNEL_HASH = "579068f057de25e9bd4f32bcfe8311f2a884b558163271dc8a4f94c3be8e90dd"
LICENSE_HASH = "6675c4a1e6ecda95cfc1d55540d264a08ebb61ef3ec5c0dfa2076d112f60c042"


def authenticated_turn(source):
    if hashlib.sha256(source).hexdigest() != CHANNEL_HASH:
        raise ValueError(
            "The ICE channel changed. Review TLS ownership before updating."
        )
    code = source.decode("utf-8")
    start = code.index("                                // Wrap in SslStream.")
    end = code.index("                                    _tlsStreams.TryAdd(", start)
    # Use platform chain and hostname checks on the actual stream that owns
    # this allocation. No secondary connection or application-wide callback.
    code = (
        code[:start]
        + """                                sslStream = new SslStream(new NetworkStream(sendSocket, false), false);
                                try
                                {
                                    using var handshake = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                                    sslStream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                                    {
                                        TargetHost = iceServer._uri.Host
                                    }, handshake.Token).GetAwaiter().GetResult();

"""
        + code[end:]
    )
    start = code.index(
        "                                    logger.LogError(tlsEx,", start
    )
    end = code.index(
        "                                    return SocketError.SocketError;", start
    )
    code = (
        code[:start]
        + """                                    sslStream.Dispose();
                                    sendSocket.Dispose();
                                    logger.LogError("ICE TLS handshake failed ({ErrorType}).", tlsEx.GetType().Name);
"""
        + code[end:]
    )
    return code.encode("utf-8")


def archive(repository, output):
    git = ["git", "-C", str(repository)]
    tree = subprocess.check_output([*git, "ls-tree", "-r", "-z", REVISION])
    files = {}
    for entry in tree.rstrip(b"\0").split(b"\0"):
        attrs, raw = entry.split(b"\t", 1)
        path = raw.decode()
        if path == "LICENSE.md" or (
            path.startswith("src/SIPSorcery/") and path.endswith(".cs")
        ):
            name = path.removeprefix("src/SIPSorcery/")
            if name in files or ".." in Path(name).parts or Path(name).is_absolute():
                raise ValueError("Invalid upstream path")
            mode, kind, key = attrs.split()
            if mode not in (b"100644", b"100755") or kind != b"blob":
                raise ValueError("Unexpected upstream file type")
            files[name] = key
    if len(files) != 285 or CHANNEL not in files or "LICENSE.md" not in files:
        raise ValueError("Upstream input inventory changed")
    with zipfile.ZipFile(output, "x") as bundle:
        for name, key in sorted(files.items()):
            blob = subprocess.check_output([*git, "cat-file", "blob", key.decode()])
            if name == CHANNEL:
                blob = authenticated_turn(blob)
            elif (
                name == "LICENSE.md"
                and hashlib.sha256(blob).hexdigest() != LICENSE_HASH
            ):
                raise ValueError("Review the upstream license")
            # Stored entries keep the hash independent of the build host's zlib.
            item = zipfile.ZipInfo(name)
            item.create_system = 3
            item.external_attr = 0o100644 << 16
            bundle.writestr(item, blob)
    print(hashlib.sha256(output.read_bytes()).hexdigest())


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("repository", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    archive(args.repository, args.output)
