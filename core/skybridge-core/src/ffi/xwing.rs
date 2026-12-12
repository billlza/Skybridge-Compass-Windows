//! Fixed-size X-Wing operations for the product handshake. Only the protected
//! identity owner on the client retains the per-device private seed.
use super::{guard_error_code, SkybridgeErrorCode};
use crate::pqc::{KemProvider, XWingHybridKem};
use std::ptr;
use x_wing::{
    DecapsulationKeyRejectNonContrib, Decapsulator, KeyExport, TryDecapsulate, CIPHERTEXT_SIZE,
    DECAPSULATION_KEY_SIZE, ENCAPSULATION_KEY_SIZE,
};
use zeroize::{Zeroize, Zeroizing};

const SECRET_SIZE: usize = 32;

/// # Safety
/// After length/null validation the caller must supply a readable seed.
unsafe fn load_seed(seed: *const u8) -> DecapsulationKeyRejectNonContrib {
    let mut buffer = Zeroizing::new([0; DECAPSULATION_KEY_SIZE]);
    unsafe { ptr::copy_nonoverlapping(seed, buffer.as_mut_ptr(), buffer.len()) };
    DecapsulationKeyRejectNonContrib::from(*buffer)
}

/// Derive a stable public key from the owner's 32-byte random X-Wing seed.
///
/// # Safety
/// Inputs and outputs must be disjoint valid buffers of the specified lengths.
#[cfg_attr(not(test), no_mangle)]
pub unsafe extern "C" fn skybridge_xwing_public_key(
    seed: *const u8,
    seed_len: usize,
    public_key: *mut u8,
    public_len: usize,
) -> SkybridgeErrorCode {
    guard_error_code(|| {
        if seed_len != DECAPSULATION_KEY_SIZE
            || public_len != ENCAPSULATION_KEY_SIZE
            || seed.is_null()
            || public_key.is_null()
        {
            return SkybridgeErrorCode::InvalidInput;
        }
        let private = unsafe { load_seed(seed) };
        let bytes = private.encapsulation_key().to_bytes();
        unsafe { ptr::copy_nonoverlapping(bytes.as_ptr(), public_key, bytes.len()) };
        SkybridgeErrorCode::Ok
    })
}

/// Encapsulate to the selected hybrid key using the core provider.
///
/// # Safety
/// Inputs and outputs must be disjoint valid buffers of the specified lengths.
#[cfg_attr(not(test), no_mangle)]
pub unsafe extern "C" fn skybridge_xwing_encapsulate(
    public_key: *const u8,
    public_len: usize,
    ciphertext: *mut u8,
    ciphertext_len: usize,
    secret: *mut u8,
    secret_len: usize,
) -> SkybridgeErrorCode {
    guard_error_code(|| {
        if public_len != ENCAPSULATION_KEY_SIZE
            || ciphertext_len != CIPHERTEXT_SIZE
            || secret_len != SECRET_SIZE
            || public_key.is_null()
            || ciphertext.is_null()
            || secret.is_null()
        {
            return SkybridgeErrorCode::InvalidInput;
        }
        unsafe { ptr::write_bytes(secret, 0, SECRET_SIZE) };
        let public = unsafe { std::slice::from_raw_parts(public_key, public_len) };
        let Ok(result) = XWingHybridKem.encapsulate(public) else {
            return SkybridgeErrorCode::CryptoError;
        };
        if result.ciphertext.len() != ciphertext_len || result.shared_secret.len() != secret_len {
            return SkybridgeErrorCode::CryptoError;
        }
        unsafe {
            ptr::copy_nonoverlapping(result.ciphertext.as_ptr(), ciphertext, ciphertext_len);
            ptr::copy_nonoverlapping(result.shared_secret.as_ptr(), secret, secret_len);
        }
        SkybridgeErrorCode::Ok
    })
}

/// Decapsulate with the crate's contributory X25519 check. Authentication
/// still requires the product transcript, signature and Finished verification.
///
/// # Safety
/// Inputs and outputs must be disjoint valid buffers of the specified lengths.
#[cfg_attr(not(test), no_mangle)]
pub unsafe extern "C" fn skybridge_xwing_decapsulate(
    seed: *const u8,
    seed_len: usize,
    ciphertext: *const u8,
    ciphertext_len: usize,
    secret: *mut u8,
    secret_len: usize,
) -> SkybridgeErrorCode {
    guard_error_code(|| {
        if seed_len != DECAPSULATION_KEY_SIZE
            || ciphertext_len != CIPHERTEXT_SIZE
            || secret_len != SECRET_SIZE
            || seed.is_null()
            || ciphertext.is_null()
            || secret.is_null()
        {
            return SkybridgeErrorCode::InvalidInput;
        }
        unsafe { ptr::write_bytes(secret, 0, SECRET_SIZE) };
        let key = unsafe { load_seed(seed) };
        let bytes = unsafe { std::slice::from_raw_parts(ciphertext, ciphertext_len) };
        let Ok(message) = x_wing::Ciphertext::try_from(bytes) else {
            return SkybridgeErrorCode::InvalidInput;
        };
        let Ok(mut result) = key.try_decapsulate(&message) else {
            return SkybridgeErrorCode::CryptoError;
        };
        unsafe { ptr::copy_nonoverlapping(result.as_ptr(), secret, SECRET_SIZE) };
        result.zeroize();
        SkybridgeErrorCode::Ok
    })
}
