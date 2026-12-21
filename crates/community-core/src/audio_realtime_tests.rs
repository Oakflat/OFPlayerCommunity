use super::*;
use std::thread;
use windows::Win32::System::Threading::GetPriorityClass;

#[test]
fn process_priority_and_timer_follow_overlapping_guards() {
    elevate_audio_host_process();
    let process = unsafe { GetCurrentProcess() };
    if BOOST.lock().unwrap().active == 0 {
        assert_eq!(
            unsafe { GetPriorityClass(process) },
            ABOVE_NORMAL_PRIORITY_CLASS.0
        );
    }
    let first = PlaybackBoostGuard::enter();
    let second = thread::spawn(PlaybackBoostGuard::enter).join().unwrap();
    let verify_high = |minimum_active| {
        let boost = BOOST.lock().unwrap();
        assert!(boost.active >= minimum_active);
        assert!(boost.timer_requested);
        assert_eq!(unsafe { GetPriorityClass(process) }, HIGH_PRIORITY_CLASS.0);
    };
    verify_high(2);
    drop(first);
    verify_high(1);
    drop(second);
    let boost = BOOST.lock().unwrap();
    if boost.active == 0 {
        assert!(!boost.timer_requested);
        assert_eq!(
            unsafe { GetPriorityClass(process) },
            ABOVE_NORMAL_PRIORITY_CLASS.0
        );
    }
}

fn thread_qos() -> windows::core::Result<THREAD_POWER_THROTTLING_STATE> {
    let mut value = THREAD_POWER_THROTTLING_STATE {
        Version: THREAD_POWER_THROTTLING_CURRENT_VERSION,
        ..Default::default()
    };
    unsafe {
        GetThreadInformation(
            GetCurrentThread(),
            ThreadPowerThrottling,
            (&raw mut value).cast(),
            size_of_val(&value) as u32,
        )?;
    }
    Ok(value)
}

#[test]
fn decode_guard_sets_priority_and_restores_thread_attributes() {
    thread::spawn(|| {
        let thread = unsafe { GetCurrentThread() };
        let original = unsafe { GetThreadPriority(thread) };
        let qos_before = thread_qos().ok();
        let guard = AudioDecodeThreadGuard::enter();
        assert_eq!(
            unsafe { GetThreadPriority(thread) },
            THREAD_PRIORITY_ABOVE_NORMAL.0
        );
        if let Ok(qos) = thread_qos() {
            assert_ne!(qos.ControlMask & THREAD_POWER_THROTTLING_EXECUTION_SPEED, 0);
            assert_eq!(qos.StateMask & THREAD_POWER_THROTTLING_EXECUTION_SPEED, 0);
        }
        drop(guard);
        assert_eq!(unsafe { GetThreadPriority(thread) }, original);
        if let Some(before) = qos_before {
            let after = thread_qos().unwrap();
            assert_eq!(
                (after.ControlMask, after.StateMask),
                (before.ControlMask, before.StateMask)
            );
        }
    })
    .join()
    .unwrap();
}

#[test]
fn render_guard_uses_mmcss_or_critical_thread_priority_and_reverts() {
    thread::spawn(|| {
        let thread = unsafe { GetCurrentThread() };
        let original = unsafe { GetThreadPriority(thread) };
        let guard = AudioRealtimeThreadGuard::enter();
        if guard._mmcss.is_none() {
            assert!(guard._fallback.as_ref().unwrap().0.is_some());
            assert_eq!(
                unsafe { GetThreadPriority(thread) },
                THREAD_PRIORITY_TIME_CRITICAL.0
            );
        }
        drop(guard);
        assert_eq!(unsafe { GetThreadPriority(thread) }, original);

        let fallback = ThreadPriority::set(THREAD_PRIORITY_TIME_CRITICAL);
        assert_eq!(
            unsafe { GetThreadPriority(thread) },
            THREAD_PRIORITY_TIME_CRITICAL.0
        );
        drop(fallback);
        assert_eq!(unsafe { GetThreadPriority(thread) }, original);
    })
    .join()
    .unwrap();
}

#[test]
fn cpal_promotion_is_thread_local_and_only_initialized_once() {
    thread::spawn(|| {
        ensure_current_thread_realtime();
        let promotion = CALLBACK_SCHEDULING.with(|guard| guard as *const _);
        ensure_current_thread_realtime();
        CALLBACK_SCHEDULING.with(|guard| {
            assert_eq!(promotion, guard as *const _);
            assert!(guard._mmcss.is_some() || guard._fallback.as_ref().unwrap().0.is_some());
        });
    })
    .join()
    .unwrap();
}
