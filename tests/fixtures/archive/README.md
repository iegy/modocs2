# RAR fixtures

RAR archives cannot be created with free tools, so these four come unchanged
(uudecoded) from the libarchive test suite at tag v3.8.1, BSD-2-Clause,
https://github.com/libarchive/libarchive/tree/v3.8.1/libarchive/test:

| Fixture | Upstream file |
| --- | --- |
| rar4-links.rar | test_read_format_rar.rar.uu (file, symbolic link, folders) |
| rar5-unicode.rar | test_read_format_rar5_unicode.rar.uu (Unicode names, hard and symbolic links) |
| rar5-solid.rar | test_read_format_rar5_solid.rar.uu (solid RAR5) |
| rar4-encrypted.rar | test_read_format_rar_encryption_data.rar.uu (encrypted data) |

Every other archive in the tests is built at run time.

`hostile-names.zip` is ours (Python `zipfile`, stored, fixed dates). It holds
one ordinary file next to entries that must never be written: a parent
escape, a rooted path, a drive path, a device name and a name that differs
from another only in case. The Windows smoke opens it in Mo Archive.
