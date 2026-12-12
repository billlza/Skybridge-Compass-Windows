use skybridge_core::ffi::{
    skybridge_xwing_decapsulate, skybridge_xwing_encapsulate, skybridge_xwing_public_key,
    SkybridgeErrorCode,
};
use skybridge_core::pqc::{KemProvider, XWingHybridKem};
use std::ptr;
use x_wing::{DecapsulationKey, Decapsulator, KeyExport};

#[test]
fn desktop_xwing_matches_provider_and_binds_the_original_seed() {
    let mut seed = [0; 32];
    getrandom::fill(&mut seed).unwrap();
    let mut public = [0; 1216];
    let mut ciphertext = [0; 1120];
    let mut sent = [0; 32];
    let mut received = [0; 32];

    unsafe {
        assert_eq!(
            skybridge_xwing_public_key(seed.as_ptr(), 32, public.as_mut_ptr(), 1216),
            SkybridgeErrorCode::Ok
        );
    }
    let expected = DecapsulationKey::from(seed).encapsulation_key().to_bytes();
    assert_eq!(expected.as_slice(), public);
    let peer = XWingHybridKem.generate().unwrap();
    unsafe {
        assert_eq!(
            skybridge_xwing_encapsulate(
                peer.encapsulation_key().as_ptr(),
                1216,
                ciphertext.as_mut_ptr(),
                1120,
                sent.as_mut_ptr(),
                32
            ),
            SkybridgeErrorCode::Ok
        );
    }
    let valid = XWingHybridKem.decapsulate(&peer, &ciphertext).unwrap();
    assert!(valid.as_slice() == sent);
    let fresh = XWingHybridKem.encapsulate(&public).unwrap();
    for changed in [false, true] {
        if changed {
            seed[0] ^= 1;
        }
        unsafe {
            assert_eq!(
                skybridge_xwing_decapsulate(
                    seed.as_ptr(),
                    32,
                    fresh.ciphertext.as_ptr(),
                    1120,
                    received.as_mut_ptr(),
                    32
                ),
                SkybridgeErrorCode::Ok
            );
        }
        assert_eq!(fresh.shared_secret.as_slice() == received, !changed);
    }
}

#[test]
fn desktop_xwing_rejects_invalid_lengths_nulls_and_noncontributory_input() {
    let seed = [91; 32];
    let mut public = [0; 1216];
    let mut ciphertext = [0; 1120];
    let mut secret = [43; 32];
    unsafe {
        assert_eq!(
            skybridge_xwing_public_key(seed.as_ptr(), 31, public.as_mut_ptr(), 1216),
            SkybridgeErrorCode::InvalidInput
        );
        assert_eq!(
            skybridge_xwing_public_key(seed.as_ptr(), 32, ptr::null_mut(), 1216),
            SkybridgeErrorCode::InvalidInput
        );
        assert_eq!(
            skybridge_xwing_encapsulate(
                public.as_ptr(),
                1184,
                ciphertext.as_mut_ptr(),
                1120,
                secret.as_mut_ptr(),
                32
            ),
            SkybridgeErrorCode::InvalidInput
        );
        assert_eq!(
            skybridge_xwing_decapsulate(
                seed.as_ptr(),
                32,
                ciphertext.as_ptr(),
                1088,
                secret.as_mut_ptr(),
                32
            ),
            SkybridgeErrorCode::InvalidInput
        );
        assert_eq!(
            skybridge_xwing_decapsulate(
                seed.as_ptr(),
                32,
                ciphertext.as_ptr(),
                1120,
                secret.as_mut_ptr(),
                32
            ),
            SkybridgeErrorCode::CryptoError
        );
    }
    assert!(secret.iter().all(|byte| *byte == 0));
}
