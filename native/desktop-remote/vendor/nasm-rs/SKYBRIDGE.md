# Windows OpenH264 build helper

This directory carries the build-time source of [nasm-rs 0.3.2](https://github.com/medek/nasm-rs/tree/3eed9e4e1f34212a3eccfeef3c946c000d58ced5).
The crates.io archive has SHA-256 `706bf8a5e8c8ddb99128c3291d31bd21f4bcde17f0f4c20ec678d85c74faa149`.
The original authors, licenses and README are retained. The manifest starts from Cargo.toml.orig without its duplicate homepage field. Cargo.lock here is for standalone tests.

OpenH264 0.9.10 compiles three separate `dct.asm` files for its common, decoder and encoder libraries.
The upstream helper names all three objects `dct.o`. The objects land in the same output
directory and are later bundled together in one Rust archive. MSVC reports LNK4255 and drops
debug information for those objects.

The local patch prefixes each object with a hash of the input directory, tests the three
actual input names and reports a missing filename as a build error. It preserves the assembly
and debug flags. Remaining changes provide a default constructor, scope parallel imports and
remove redundant borrows and an unnecessary map operation under the repository's strict lint settings.

When upstream gives these inputs distinct archive member names, update the lockfile and
remove this directory, the path patch and the standalone helper checks. Keep checking the
three assembled objects on Windows and verify the debug link is free of LNK4255.
