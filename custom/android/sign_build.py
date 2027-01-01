#!/usr/bin/env python3
"""用本地密钥重新签名修改后的 PhoneBox APK（不包含任何密钥）。

首次运行若 key-dir 中没有 key.pem/cert.pem 会自动生成一套新密钥；
请务必自行备份 key-dir，后续升级必须使用同一套密钥才能覆盖安装。

依赖：pip install cryptography
用法：
    python sign_build.py --orig 官方.apk --build 解包修改目录 --out 输出.apk --key-dir 签名密钥目录
"""
import argparse
import base64
import datetime
import hashlib
import os
import sys
import zipfile

from cryptography import x509
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import rsa
from cryptography.hazmat.primitives.serialization import pkcs7
from cryptography.x509.oid import NameOID


def load_or_make_key(keydir):
    os.makedirs(keydir, exist_ok=True)
    keypath = os.path.join(keydir, "key.pem")
    certpath = os.path.join(keydir, "cert.pem")
    derpath = os.path.join(keydir, "cert.der")
    if os.path.exists(keypath) and os.path.exists(certpath):
        key = serialization.load_pem_private_key(open(keypath, "rb").read(), password=None)
        cert = x509.load_pem_x509_certificate(open(certpath, "rb").read())
        return key, cert
    key = rsa.generate_private_key(public_exponent=65537, key_size=2048)
    subject = issuer = x509.Name([
        x509.NameAttribute(NameOID.COMMON_NAME, "PhoneBox Custom Patch"),
        x509.NameAttribute(NameOID.ORGANIZATION_NAME, "phonebox-local"),
        x509.NameAttribute(NameOID.COUNTRY_NAME, "CN"),
    ])
    now = datetime.datetime.now(datetime.timezone.utc)
    cert = (
        x509.CertificateBuilder()
        .subject_name(subject)
        .issuer_name(issuer)
        .public_key(key.public_key())
        .serial_number(x509.random_serial_number())
        .not_valid_before(now - datetime.timedelta(days=1))
        .not_valid_after(now + datetime.timedelta(days=3650))
        .add_extension(x509.BasicConstraints(ca=True, path_length=None), critical=True)
        .sign(key, hashes.SHA256())
    )
    open(keypath, "wb").write(key.private_bytes(
        serialization.Encoding.PEM,
        serialization.PrivateFormat.PKCS8,
        serialization.NoEncryption(),
    ))
    open(certpath, "wb").write(cert.public_bytes(serialization.Encoding.PEM))
    open(derpath, "wb").write(cert.public_bytes(serialization.Encoding.DER))
    print("已生成新签名密钥，请立即备份目录:", keydir)
    return key, cert


def jar_header(key, value):
    line = (key + ": " + value).encode("utf-8")
    out = b""
    first = True
    while len(line) > 72:
        chunk = line[:72]
        while chunk and (chunk[-1] & 0xC0) == 0x80:
            chunk = chunk[:-1]
        out += (chunk if first else b" " + chunk) + b"\r\n"
        line = line[len(chunk):]
        first = False
    out += (line if first else b" " + line) + b"\r\n"
    return out


def build(orig_path, build_dir, out_path, keydir):
    orig = zipfile.ZipFile(orig_path)
    entries = []
    for zi in orig.infolist():
        if zi.is_dir():
            continue
        if zi.filename.startswith("META-INF/"):
            continue
        path = os.path.join(build_dir, zi.filename.replace("/", os.sep))
        if not os.path.exists(path):
            print("缺少文件:", zi.filename)
            sys.exit(1)
        entries.append((zi.filename, open(path, "rb").read(), zi))

    orig_names = {zi.filename for zi in orig.infolist()}
    www = os.path.join(build_dir, "assets", "www")
    for extra in ["assets/www/pb-cq.js", "assets/www/pb-fixes.css"]:
        if extra not in orig_names:
            entries.append((extra, open(os.path.join(www, os.path.basename(extra)), "rb").read(), None))

    mf = bytearray()
    mf += jar_header("Manifest-Version", "1.0")
    mf += jar_header("Created-By", "PhoneBox Custom Build")
    mf += b"\r\n"
    sections = []
    for name, data, zi in entries:
        digest = base64.b64encode(hashlib.sha256(data).digest()).decode("ascii")
        sec = jar_header("Name", name) + jar_header("SHA-256-Digest", digest) + b"\r\n"
        sections.append((name, sec))
        mf += sec
    mf = bytes(mf)

    sf = bytearray()
    sf += jar_header("Signature-Version", "1.0")
    sf += jar_header("Created-By", "PhoneBox Custom Build")
    sf += jar_header("SHA-256-Digest-Manifest", base64.b64encode(hashlib.sha256(mf).digest()).decode("ascii"))
    sf += b"\r\n"
    for name, sec in sections:
        sf += jar_header("Name", name) + jar_header("SHA-256-Digest", base64.b64encode(hashlib.sha256(sec).digest()).decode("ascii")) + b"\r\n"
    sf = bytes(sf)

    key, cert = load_or_make_key(keydir)
    builder = pkcs7.PKCS7SignatureBuilder().set_data(sf).add_signer(cert, key, hashes.SHA256())
    sig = builder.sign(serialization.Encoding.DER, [
        pkcs7.PKCS7Options.DetachedSignature,
        pkcs7.PKCS7Options.Binary,
        pkcs7.PKCS7Options.NoCapabilities,
    ])

    os.makedirs(os.path.dirname(os.path.abspath(out_path)), exist_ok=True)
    if os.path.exists(out_path):
        os.remove(out_path)
    with zipfile.ZipFile(out_path, "w", zipfile.ZIP_DEFLATED) as zout:
        for name, data, zi in entries:
            if zi is not None:
                nzi = zipfile.ZipInfo(zi.filename, date_time=zi.date_time)
                nzi.compress_type = zi.compress_type
                nzi.external_attr = zi.external_attr
                nzi.internal_attr = zi.internal_attr
                nzi.create_system = zi.create_system
                nzi.flag_bits = zi.flag_bits & 0x800
            else:
                nzi = zipfile.ZipInfo(name, date_time=(2026, 1, 1, 0, 0, 0))
                nzi.compress_type = zipfile.ZIP_DEFLATED
                nzi.external_attr = 0o600 << 16
            zout.writestr(nzi, data)
        for name, data in [("META-INF/MANIFEST.MF", mf), ("META-INF/CERT.SF", sf), ("META-INF/CERT.RSA", sig)]:
            nzi = zipfile.ZipInfo(name, date_time=(2026, 1, 1, 0, 0, 0))
            nzi.compress_type = zipfile.ZIP_DEFLATED
            nzi.external_attr = 0o600 << 16
            zout.writestr(nzi, data)
    print("已输出:", out_path, os.path.getsize(out_path), "字节，条目数:", len(entries) + 3)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--orig", required=True, help="官方原始 APK")
    ap.add_argument("--build", required=True, help="解包并修改后的 APK 目录")
    ap.add_argument("--out", required=True, help="输出 APK")
    ap.add_argument("--key-dir", required=True, help="本地签名密钥目录（不要提交到 Git）")
    a = ap.parse_args()
    build(os.path.abspath(a.orig), os.path.abspath(a.build), os.path.abspath(a.out), os.path.abspath(a.key_dir))


if __name__ == "__main__":
    main()
