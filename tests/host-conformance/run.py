"""Black-box DAWVC receiver checks. Use only a disposable, empty test repository."""
import argparse
import asyncio
import json
import re
import struct
import tempfile
from contextlib import asynccontextmanager
from pathlib import Path

HERE = Path(__file__).resolve().parent
OBJECTS = json.loads((HERE / "vectors.json").read_text(encoding="utf-8"))
ROOT = OBJECTS["root"]["hash"]
REPO_ID = "00000000-0000-4000-8000-000000000004"
WRITE = "conformance/write"
READ = "conformance/read"
BRANCH = "main"


def check(ok, reason):
    if not ok:
        raise AssertionError(reason)


class Channel:
    def __init__(self, process, version):
        self.input = process.stdout
        self.output = process.stdin
        self.version = version

    async def send(self, operation, **fields):
        data = json.dumps(dict(Version=self.version, Operation=operation, **fields)).encode()
        self.output.write(struct.pack(">i", len(data)) + data)
        await self.output.drain()

    async def reply(self, errors=(None,), allow_eof=False):
        first = await self.input.read(1)
        if allow_eof and not first:
            return None
        check(first, "unexpected EOF")
        size, = struct.unpack(">i", first + await self.input.readexactly(3))
        check(0 < size <= 1048576, "invalid frame size")
        frame = json.loads((await self.input.readexactly(size)).decode("utf-8"))
        allowed = {"Version", "Error", "Configuration", "Capabilities", "Refs",
                   "Exists", "Ready", "Received", "Length"}
        check(isinstance(frame, dict) and frame.keys() <= allowed, "unknown response fields")
        check(type(frame["Version"]) is int and frame["Version"] == self.version, "version changed")
        for key in ("Exists", "Ready", "Received"):
            check(type(frame.get(key, False)) is bool, "invalid response boolean")
        if self.version == 1:
            check("Capabilities" not in frame, "v2 field on v1 connection")
        code = frame.get("Error")
        check(code in errors, f"expected {errors}, received {code!r}")
        if code:
            check(all(frame.get(key) is None for key in ("Configuration", "Refs", "Capabilities"))
                  and not any(frame.get(key) for key in ("Exists", "Ready", "Received", "Length")),
                  "data on error")
            check(await self.input.read(1) == b"", "expected terminal error")
        return frame

    async def call(self, operation, errors=(None,), **fields):
        await self.send(operation, **fields)
        return await self.reply(errors)

    async def put(self, name, existing=False):
        obj = OBJECTS[name]
        data = obj["payload"].encode()
        frame = await self.call("put", Hash=obj["hash"], Type=obj["type"], Length=len(data))
        check(frame.get("Ready", False) is (not existing), f"unexpected Ready for {name}")
        if not existing:
            self.output.write(data)
            await self.output.drain()
            check((await self.reply()).get("Received") is True, f"missing receipt for {name}")

    async def download(self, name):
        obj = OBJECTS[name]
        data = obj["payload"].encode()
        header = struct.pack("<4sHH8xQ32s", b"DWVC", 1, obj["type"], len(data),
                             bytes.fromhex(obj["hash"]))
        frame = await self.call("get", Hash=obj["hash"])
        check(frame.get("Exists") is True and frame["Length"] == len(header + data),
              f"missing or wrong length for {name}")
        check(await self.input.readexactly(frame["Length"]) == header + data,
              f"wrong envelope or payload for {name}")


class Suite:
    def __init__(self, command, version):
        self.command = command
        self.version = version

    @asynccontextmanager
    async def connect(self, alias=WRITE):
        proc = await asyncio.create_subprocess_exec(
            *self.command, stdin=asyncio.subprocess.PIPE, stdout=asyncio.subprocess.PIPE,
            stderr=asyncio.subprocess.DEVNULL)
        try:
            channel = Channel(proc, self.version)
            if alias == "conformance/denied":
                await channel.call("hello", ("denied",), Repository=alias)
            else:
                hello = await channel.call("hello", Repository=alias)
                # This test profile uses the simple block YAML fixture supplied below.
                ids = re.findall(r"^repositoryId:[ \t]*(.+)$", hello["Configuration"], re.MULTILINE)
                check(len(ids) == 1 and ids[0].strip().strip("\"'") == REPO_ID,
                      "wrong test repository identity")
                if self.version == 2:
                    caps = hello["Capabilities"]
                    check(2 in caps["Versions"] and caps["Read"] is True, "missing read capability")
                    check(caps["Write"] is (alias == WRITE), "wrong write capability")
                    if alias == WRITE:
                        check("validate" in caps["Features"], "missing validate feature")
            yield channel
            proc.stdin.close()
            await proc.wait()
            check(await proc.stdout.read(1) == b"", "unexpected trailing output")
        finally:
            if proc.returncode is None:
                proc.kill()
                await proc.wait()

    async def refs(self, tip=None):
        async with self.connect(READ) as c:
            refs = (await c.call("refs"))["Refs"]
            expected = [] if tip is None else [{"Name": BRANCH, "Commit": tip}]
            check(refs == expected, "unexpected published refs")

    async def permissions(self):
        await self.refs()
        async with self.connect() as c:
            check((await c.call("refs"))["Refs"] == [], "writer repository must be empty")
            for obj in OBJECTS.values():
                check((await c.call("exists", Hash=obj["hash"])).get("Exists", False) is False,
                      "fixture already present, use a fresh repository")
        async with self.connect("conformance/denied"):
            pass
        async with self.connect(READ) as c:
            await c.call("begin", ("denied",), Branch=BRANCH)
        await self.refs()

    async def missing(self):
        async with self.connect() as c:
            await c.call("begin", Branch=BRANCH)
            await c.put("root")
            await c.call("publish", ("integrity",), Tip=ROOT)
        await self.refs()

    async def bad_upload(self, interrupt):
        obj = OBJECTS["blob"]
        data = obj["payload"].encode()
        async with self.connect() as c:
            await c.call("begin", Branch=BRANCH)
            ready = await c.call("put", Hash=obj["hash"], Type=1, Length=len(data))
            check(ready.get("Ready") is True, "expected upload")
            c.output.write(data[:-1] if interrupt else data[:-1] + b"!")
            await c.output.drain()
            if interrupt:
                c.output.close()
                # EOF can produce a final error or a silent disconnect.
                await c.reply(("remote", "integrity"), allow_eof=True)
            else:
                await c.reply(("integrity",))
        await self.refs()
        async with self.connect() as c:
            check(not (await c.call("exists", Hash=obj["hash"])).get("Exists"), "bad blob visible")
            await c.call("begin", Branch=BRANCH)  # previous session released its lock

    async def transfer(self):
        async with self.connect() as c:
            await c.call("validate", Branch=BRANCH)
            await c.call("begin", Branch=BRANCH)
            for name in ("blob", "snapshot", "root"):
                await c.put(name)
            await c.call("publish", Tip=ROOT)
        await self.refs(ROOT)
        async with self.connect(READ) as c:
            for name in ("blob", "snapshot", "root"):
                await c.download(name)

    async def race(self):
        barrier = asyncio.Barrier(2)

        async def contender(name):
            async with self.connect() as c:
                await c.call("validate", Branch=BRANCH, ExpectedTip=ROOT)
                await barrier.wait()
                result = await c.call("begin", (None, "remote", "denied"),
                                      Branch=BRANCH, ExpectedTip=ROOT)
                if result.get("Error"):
                    return None
                await c.put("blob", existing=True)
                await c.put(name)
                tip = OBJECTS[name]["hash"]
                result = await c.call("publish", (None, "denied", "remote"), Tip=tip)
                return None if result.get("Error") else name

        async with asyncio.TaskGroup() as group:
            tasks = [group.create_task(contender(name)) for name in ("left", "right")]
        winners = [task.result() for task in tasks if task.result()]
        check(len(winners) == 1, "expected exactly one successful publication")
        winner = winners[0]
        tip = OBJECTS[winner]["hash"]
        await self.refs(tip)
        async with self.connect(READ) as c:
            await c.download(winner)
        async with self.connect() as c:
            await c.call("begin", ("denied",), Branch=BRANCH, ExpectedTip=ROOT)
        async with self.connect() as c:
            await c.call("begin", Branch=BRANCH, ExpectedTip=tip)
            await c.call("publish", ("non-fast-forward",), Tip=ROOT)
        await self.refs(tip)

    async def run(self):
        for label, scenario in [
            ("access", self.permissions),
            ("corrupt upload", lambda: self.bad_upload(False)),
            ("interrupted upload", lambda: self.bad_upload(True)),
            ("incomplete closure", self.missing),
            ("publish and download", self.transfer),
            ("competing pushes and stale updates", self.race),
        ]:
            print(f"v{self.version} RUN {label}", flush=True)
            async with asyncio.timeout(45):
                await scenario()
            print(f"v{self.version} PASS {label}", flush=True)


def reference(directory, dll):
    root = Path(directory)
    (root / "objects").mkdir()
    (root / "refs" / "heads").mkdir(parents=True)
    (root / "dawvc.yaml").write_text(
        f"schemaVersion: 1\nrepositoryId: {REPO_ID}\nprojectName: Fixture\n"
        "primaryArtifact: song.flp\ndefaultBranch: main\n", encoding="utf-8")
    policy = root / "serve.json"
    policy.write_text(json.dumps({"Repositories": {
        WRITE: {"Path": str(root), "AllowPush": True},
        READ: {"Path": str(root), "AllowPush": False},
    }}), encoding="utf-8")
    return ["dotnet", dll, "serve", "--config", str(policy)]


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--version", type=int, choices=[1, 2], default=2)
    target = parser.add_mutually_exclusive_group(required=True)
    target.add_argument("--dll", help="reference dawvc.dll, uses temporary storage")
    target.add_argument("--command", nargs=argparse.REMAINDER, help="external receiver and arguments")
    args = parser.parse_args()
    if args.command == []:
        parser.error("receiver command required")
    with tempfile.TemporaryDirectory() as directory:
        command = args.command or reference(directory, args.dll)
        asyncio.run(Suite(command, args.version).run())
