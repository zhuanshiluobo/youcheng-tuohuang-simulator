"""从官方 Unity 发布包提取 Windows 测试使用的 EOS SDK，保留原始绑定、DLL 和许可证。"""

import argparse
import gzip
import hashlib
import io
import json
import tarfile
from pathlib import Path


VERSION = "6.3.0"
SHA256 = "4d757b44d5f9d04c0020983061b317ced4540b70ed889aa9a61f8786295b8e18"
PACKAGE = "com.nomadcity.eos-sdk-windows"
NATIVE = "package/Runtime/Windows/x64/"


def include(name):
    return (name.startswith("package/Runtime/EOS_SDK/") or
            name in {"package/LICENSE.md", "package/LICENSE.md.meta", "package/Runtime.meta",
                     "package/Runtime/EOS_SDK.meta", "package/Runtime/Windows.meta",
                     "package/Runtime/Windows/x64.meta"} or
            name in {NATIVE + filename + suffix
                     for filename in ("EOSSDK-Win64-Shipping.dll", "license.txt", "ThirdPartySoftwareNotice.txt")
                     for suffix in ("", ".meta")})


def add(archive, name, data):
    info = tarfile.TarInfo(name)
    info.size = len(data)
    archive.addfile(info, io.BytesIO(data))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("upstream", type=Path)
    args = parser.parse_args()
    if hashlib.sha256(args.upstream.read_bytes()).hexdigest() != SHA256:
        parser.error("发布包 SHA-256 不匹配")
    output = Path(__file__).resolve().parents[2] / "Packages" / f"{PACKAGE}-{VERSION}.tgz"
    manifest = dict(name=PACKAGE, version=VERSION, unity="2022.3",
                    displayName="NoMadCity EOS SDK (Windows x64)")
    with tarfile.open(args.upstream) as source, output.open("wb") as raw:
        with gzip.GzipFile(filename="", fileobj=raw, mode="wb", mtime=0) as stream:
            with tarfile.open(fileobj=stream, mode="w|") as target:
                add(target, "package/package.json", json.dumps(manifest, indent=2).encode())
                for item in source:
                    if item.isfile() and include(item.name):
                        add(target, item.name, source.extractfile(item).read())


if __name__ == "__main__":
    main()
