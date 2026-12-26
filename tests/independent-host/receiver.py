"""Small, test-only DAWVC stdio host. One preconfigured repository, synthetic data only."""
import argparse
import json
from pathlib import Path
import re
import sqlite3
import struct
import sys

from blake3 import blake3

INPUT = sys.stdin.buffer
OUTPUT = sys.stdout.buffer
MAX_OBJECT = 2 ** 21
MAX_TRANSFER = 2 ** 25
MAX_REQUESTS = 1024
FIELDS = {"Version", "Operation", "Repository", "Branch", "ExpectedTip",
          "Tip", "Hash", "Type", "Length"}


class Refusal(Exception):
    pass


def require(condition, code="integrity"):
    if not condition:
        raise Refusal(code)


def read_exact(size):
    data = INPUT.read(size)
    require(len(data) == size)
    return data


def request():
    prefix = INPUT.read(4)
    if not prefix:
        return None
    require(len(prefix) == 4, "remote")
    size, = struct.unpack(">i", prefix)
    require(0 < size <= 1048576, "remote")
    frame = json.loads(read_exact(size).decode("utf-8"))
    require(isinstance(frame, dict) and frame.keys() <= FIELDS, "remote")
    require(type(frame.get("Version")) is int, "remote")
    return frame


def digest(value, code="validation"):
    require(isinstance(value, str) and re.fullmatch("[0-9a-f]{64}", value), code)
    return value


def safe_path(path):
    require(isinstance(path, str) and path.strip() and not re.search(r'[\x00-\x1f:*?"<>|]', path))
    parts = path.replace("\\", "/").split("/")
    require(all(p not in ("", ".", "..") for p in parts))
    return "/".join(parts).casefold()


def verify_graph(tip, expected, lookup):
    pending = [(tip, 4, None)]
    seen = {}
    while pending:
        key, kind, size = pending.pop()
        digest(key, "integrity")
        if key in seen:
            previous, length = seen[key]
            require(previous == kind and size in (None, length))
            continue
        item = lookup(key)
        require(item and item[0] == kind)
        data = item[1]
        require(blake3(data).hexdigest() == key and size in (None, len(data)))
        seen[key] = (kind, len(data))
        if kind == 1:
            continue
        meta = json.loads(data)
        require(meta["schemaVersion"] == 1)
        if kind == 4:
            pending.append((meta["snapshotId"], 3, None))
            for parent in meta.get("parents") or []:
                pending.append((parent, 4, None))
        else:
            paths = set()
            for entry in meta["entries"]:
                path = safe_path(entry["path"])
                require(path not in paths)
                paths.add(path)
                require(entry["blobId"] == entry["hash"])
                require(type(entry["size"]) is int and entry["size"] >= 0)
                pending.append((entry["hash"], 1, entry["size"]))
            for dep in meta.get("dependencies") or []:
                if dep.get("relativePath"):
                    safe_path(dep["relativePath"])
    require(expected is None or seen.get(expected, (None,))[0] == 4, "non-fast-forward")


class Session:
    def __init__(self, db, drop_publish_ack=False):
        self.db = db
        self.drop_publish_ack = drop_publish_ack
        self.version = 1
        self.remaining = MAX_TRANSFER
        self.staged = {}

    def send(self, **fields):
        data = json.dumps(dict(Version=self.version, **fields)).encode()
        require(len(data) <= 1048576, "remote")
        OUTPUT.write(struct.pack(">i", len(data)) + data)
        OUTPUT.flush()

    def charge(self, length):
        require(length <= self.remaining, "denied")
        self.remaining -= length

    def stored(self, key):
        return self.db.execute("SELECT kind, body FROM objects WHERE hash=?", (key,)).fetchone()

    def check_tip(self, branch, expected):
        row = self.db.execute("SELECT tip FROM refs WHERE name=?", (branch,)).fetchone()
        require((row[0] if row else None) == expected, "denied")

    def put(self, frame):
        key = digest(frame.get("Hash"))
        kind, length = frame.get("Type"), frame.get("Length", 0)
        require(type(kind) is int and 1 <= kind <= 4)
        require(type(length) is int and 0 <= length <= MAX_OBJECT)
        existing = self.stored(key)
        if existing:
            require(existing[0] == kind and len(existing[1]) == length)
            require(blake3(existing[1]).hexdigest() == key)
            self.send(Ready=False)
            return
        self.charge(length)
        self.send(Ready=True)
        data = read_exact(length)
        require(blake3(data).hexdigest() == key)
        require(key not in self.staged)
        self.staged[key] = (kind, data)
        self.send(Received=True)

    def publish(self, tip):
        verify_graph(tip, self.expected, lambda key: self.staged.get(key) or self.stored(key))
        self.check_tip(self.branch, self.expected)
        self.db.executemany("INSERT INTO objects VALUES (?, ?, ?)",
                            ((key, *item) for key, item in self.staged.items()))
        self.db.execute("INSERT OR REPLACE INTO refs VALUES (?, ?)", (self.branch, tip))
        self.db.commit()
        self.staged.clear()
        if self.drop_publish_ack:
            raise SystemExit(0)  # Simulate loss of the reply after durable publication.
        self.send()

    def serve(self, config, legacy):
        hello = request()
        versions = [1] if legacy else [2, 1]
        require(hello and hello.get("Operation") == "hello" and hello["Version"] in versions,
                "incompatible")
        self.version = hello["Version"]
        alias = hello.get("Repository")
        require(alias in ("conformance/read", "conformance/write", "projects/song"), "denied")
        writable = alias != "conformance/read"
        reply = {"Configuration": config}
        if self.version == 2:
            reply["Capabilities"] = dict(
                Versions=versions, Read=True, Write=writable, MaxObjectBytes=MAX_OBJECT,
                MaxTransferBytes=MAX_TRANSFER, MaxRequests=MAX_REQUESTS,
                SessionTimeoutSeconds=60, Features=["validate"] if writable else [])
        self.send(**reply)
        for _ in range(MAX_REQUESTS - 1):
            frame = request()
            if frame is None:
                return
            require(frame["Version"] == self.version and frame.get("Repository") is None,
                    "incompatible")
            op = frame.get("Operation")
            if op in ("validate", "begin", "put", "publish"):
                require(writable, "denied")
            if op == "refs":
                rows = self.db.execute("SELECT name, tip FROM refs ORDER BY name")
                self.send(Refs=[dict(Name=name, Commit=tip) for name, tip in rows])
            elif op in ("exists", "get"):
                key = digest(frame.get("Hash"))
                item = self.stored(key)
                if op == "exists" or not item:
                    self.send(Exists=bool(item))
                    continue
                kind, data = item
                require(blake3(data).hexdigest() == key)
                header = struct.pack("<4sHH8xQ32s", b"DWVC", 1, kind, len(data), bytes.fromhex(key))
                self.charge(len(header) + len(data))
                self.send(Exists=True, Length=len(header) + len(data))
                OUTPUT.write(header + data)
                OUTPUT.flush()
            elif op in ("validate", "begin"):
                branch, expected = frame.get("Branch"), frame.get("ExpectedTip")
                require(isinstance(branch, str) and re.fullmatch(r"[a-zA-Z0-9_-]{1,256}", branch),
                        "validation")
                if expected is not None:
                    digest(expected)
                if op == "begin":
                    require(not self.db.in_transaction, "denied")
                    # Serialize writers across processes until publish or disconnect.
                    self.db.execute("BEGIN IMMEDIATE")
                    self.branch, self.expected = branch, expected
                self.check_tip(branch, expected)
                self.send()
            elif op in ("put", "publish"):
                require(self.db.in_transaction, "denied")
                if op == "put":
                    self.put(frame)
                else:
                    self.publish(digest(frame.get("Tip")))
            else:
                raise Refusal("remote")
        raise Refusal("remote")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("database", type=Path)
    parser.add_argument("configuration", type=Path)
    parser.add_argument("--legacy", action="store_true")
    parser.add_argument("--drop-publish-ack", action="store_true")
    args = parser.parse_args()
    db = sqlite3.connect(args.database, timeout=1)
    session = Session(db, args.drop_publish_ack)
    try:
        db.execute("CREATE TABLE IF NOT EXISTS objects(hash TEXT PRIMARY KEY, kind INTEGER, body BLOB)")
        db.execute("CREATE TABLE IF NOT EXISTS refs(name TEXT PRIMARY KEY, tip TEXT)")
        session.serve(args.configuration.read_text(encoding="utf-8-sig"), args.legacy)
        return 0
    except Refusal as error:
        session.send(Error=str(error))
    except (ValueError, KeyError, TypeError):
        session.send(Error="integrity")
    except sqlite3.Error:
        session.send(Error="remote")
    finally:
        db.close()  # Rolls back any uncommitted push, including on EOF.
    return 8


if __name__ == "__main__":
    import signal
    signal.alarm(60)
    sys.exit(main())
