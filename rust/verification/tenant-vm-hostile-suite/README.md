# Hostile tenant suite, from Rust

Runs the shared attack table from `atto-source.llvm` (`tests/tenant-vm/hostile-suite`) against the shared
tenant-VM core, through this repository's host library (`native/tenancy`), and then checks what that library
promises. The rules of the attacks are in that folder's README.

```sh
cmake -S LLVM/tools/tenant-vm -B core && cmake --build core            # libtenantvm
# LLVM/tests/tenant-vm lowers the guest, to lowered/hostile_bounds
TENANT_VM_LIB_DIR=$PWD/core cargo run --release -- GUEST SHA256 CASES_TSV
```

Passing does not admit untrusted tenants to this backend. That also needs the Spectre tests and an outside
security review.
