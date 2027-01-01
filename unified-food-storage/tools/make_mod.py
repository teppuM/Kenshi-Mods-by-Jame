import os, struct, sys

def write_empty_mod(path: str, author: str, description: str, deps: str = "gamedata.base") -> None:
    def pstr(s: str) -> bytes:
        b = s.encode("utf-8")
        return struct.pack("<i", len(b)) + b

    body = struct.pack("<i", 1) + pstr(author) + pstr(description) + pstr(deps) + pstr("")
    header = struct.pack("<ii", 17, len(body)) + body
    tail = struct.pack("<ii", 1, 0)
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "wb") as f:
        f.write(header + tail)
    print(f"Wrote {len(header + tail)} bytes to {path}")

if __name__ == "__main__":
    out_dir = os.path.normpath(os.path.join(os.path.dirname(__file__), "..", "out", "UnifiedFoodStorage"))
    write_empty_mod(
        os.path.join(out_dir, "UnifiedFoodStorage.mod"),
        author="thenamejame",
        description="Unified Food Storage: dynamically lets all general food stores and animal feeders accept all qualifying modded foods.",
    )
