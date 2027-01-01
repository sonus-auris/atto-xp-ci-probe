//! `TenantVmCApi.h`, version 1.
use std::ffi::{c_char, c_void};

pub type Raw = *mut c_void;

#[link(name = "tenantvm")]
unsafe extern "C" {
    pub fn ores_vm_c_api_version() -> u32;
    pub fn ores_vm_c_host_new(carriers: u32, max_vms: u32) -> Raw;
    pub fn ores_vm_c_host_free(host: Raw);
    pub fn ores_vm_c_guest_load(path: *const c_char, sha256: *const c_char) -> Raw;
    pub fn ores_vm_c_guest_free(guest: Raw);
    pub fn ores_vm_c_open_guest(
        host: Raw,
        tenant: *const c_char,
        guest: Raw,
        deadline_ms: u32,
        status: *mut i32,
    ) -> Raw;
    pub fn ores_vm_c_vm_free(vm: Raw);
    pub fn ores_vm_c_spawn(host: Raw, vm: Raw, kind: u32, status: *mut i32) -> Raw;
    pub fn ores_vm_c_actor_free(actor: Raw);
    pub fn ores_vm_c_call(
        host: Raw,
        actor: Raw,
        input: *const u8,
        input_length: u32,
        output: *mut u8,
        output_capacity: u32,
        output_length: *mut u32,
    ) -> i32;
    pub fn ores_vm_c_stop_actor(host: Raw, actor: Raw) -> i32;
    pub fn ores_vm_c_begin_shutdown(host: Raw, vm: Raw) -> i32;
    pub fn ores_vm_c_kill(host: Raw, vm: Raw) -> i32;
    pub fn ores_vm_c_wait_closed(host: Raw, vm: Raw) -> i32;
}
