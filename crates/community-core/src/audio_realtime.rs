#[cfg(windows)]
mod windows_scheduling {
    use std::{io::Write, marker::PhantomData, mem::size_of_val, rc::Rc, sync::Mutex};
    use windows::{
        core::w,
        Win32::{
            Foundation::HANDLE,
            Media::{timeBeginPeriod, timeEndPeriod},
            System::Threading::{
                AvRevertMmThreadCharacteristics, AvSetMmThreadCharacteristicsW,
                AvSetMmThreadPriority, GetCurrentProcess, GetCurrentThread, GetThreadInformation,
                GetThreadPriority, ProcessPowerThrottling, SetPriorityClass, SetProcessInformation,
                SetThreadInformation, SetThreadPriority, ThreadPowerThrottling,
                ABOVE_NORMAL_PRIORITY_CLASS, AVRT_PRIORITY_CRITICAL, HIGH_PRIORITY_CLASS,
                PROCESS_POWER_THROTTLING_CURRENT_VERSION, PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
                PROCESS_POWER_THROTTLING_STATE, THREAD_POWER_THROTTLING_CURRENT_VERSION,
                THREAD_POWER_THROTTLING_EXECUTION_SPEED, THREAD_POWER_THROTTLING_STATE,
                THREAD_PRIORITY, THREAD_PRIORITY_ABOVE_NORMAL, THREAD_PRIORITY_TIME_CRITICAL,
            },
        },
    };

    struct PlaybackBoost {
        active: usize,
        timer_requested: bool,
    }

    // Serialize the count and its OS side effects, including racing start/stop.
    static BOOST: Mutex<PlaybackBoost> = Mutex::new(PlaybackBoost {
        active: 0,
        timer_requested: false,
    });

    pub fn elevate_audio_host_process() {
        let boost = BOOST.lock().unwrap_or_else(|p| p.into_inner());
        let (class, label) = if boost.active == 0 {
            (ABOVE_NORMAL_PRIORITY_CLASS, "above-normal")
        } else {
            (HIGH_PRIORITY_CLASS, "high")
        };
        let power = PROCESS_POWER_THROTTLING_STATE {
            Version: PROCESS_POWER_THROTTLING_CURRENT_VERSION,
            ControlMask: PROCESS_POWER_THROTTLING_EXECUTION_SPEED,
            StateMask: 0,
        };
        let (priority, qos) = unsafe {
            let process = GetCurrentProcess();
            (
                SetPriorityClass(process, class).is_ok(),
                SetProcessInformation(
                    process,
                    ProcessPowerThrottling,
                    (&raw const power).cast(),
                    size_of_val(&power) as u32,
                )
                .is_ok(),
            )
        };
        drop(boost);
        let _ = writeln!(
            std::io::stderr().lock(),
            "ofplayer-audio-scheduling processPriority={label} priorityApplied={priority} ecoQosDisabled={qos}"
        );
    }

    pub struct PlaybackBoostGuard(());

    impl PlaybackBoostGuard {
        pub fn enter() -> Self {
            let mut boost = BOOST.lock().unwrap_or_else(|p| p.into_inner());
            if boost.active == 0 {
                unsafe {
                    let _ = SetPriorityClass(GetCurrentProcess(), HIGH_PRIORITY_CLASS);
                    boost.timer_requested = timeBeginPeriod(1) == 0;
                }
            }
            boost.active += 1;
            Self(())
        }
    }

    impl Drop for PlaybackBoostGuard {
        fn drop(&mut self) {
            let mut boost = BOOST.lock().unwrap_or_else(|p| p.into_inner());
            boost.active -= 1;
            if boost.active == 0 {
                unsafe {
                    if boost.timer_requested {
                        let _ = timeEndPeriod(1);
                        boost.timer_requested = false;
                    }
                    let _ = SetPriorityClass(GetCurrentProcess(), ABOVE_NORMAL_PRIORITY_CLASS);
                }
            }
        }
    }

    struct ThreadQos {
        previous: Option<THREAD_POWER_THROTTLING_STATE>,
        thread_bound: PhantomData<Rc<()>>,
    }

    impl ThreadQos {
        fn disable_throttling() -> Self {
            let mut previous = THREAD_POWER_THROTTLING_STATE {
                Version: THREAD_POWER_THROTTLING_CURRENT_VERSION,
                ..Default::default()
            };
            unsafe {
                let thread = GetCurrentThread();
                let size = size_of_val(&previous) as u32;
                if GetThreadInformation(
                    thread,
                    ThreadPowerThrottling,
                    (&raw mut previous).cast(),
                    size,
                )
                .is_err()
                {
                    previous.ControlMask = 0;
                    previous.StateMask = 0;
                }
                let power = THREAD_POWER_THROTTLING_STATE {
                    ControlMask: THREAD_POWER_THROTTLING_EXECUTION_SPEED,
                    StateMask: 0,
                    ..previous
                };
                let changed = SetThreadInformation(
                    thread,
                    ThreadPowerThrottling,
                    (&raw const power).cast(),
                    size,
                )
                .is_ok();
                Self {
                    previous: changed.then_some(previous),
                    thread_bound: PhantomData,
                }
            }
        }
    }

    impl Drop for ThreadQos {
        fn drop(&mut self) {
            if let Some(previous) = self.previous {
                let _ = unsafe {
                    SetThreadInformation(
                        GetCurrentThread(),
                        ThreadPowerThrottling,
                        (&raw const previous).cast(),
                        size_of_val(&previous) as u32,
                    )
                };
            }
        }
    }

    struct ThreadPriority(Option<THREAD_PRIORITY>);

    impl ThreadPriority {
        fn set(priority: THREAD_PRIORITY) -> Self {
            unsafe {
                let thread = GetCurrentThread();
                let previous = GetThreadPriority(thread);
                // GetThreadPriority returns i32::MAX on failure.
                Self(
                    (previous != i32::MAX && SetThreadPriority(thread, priority).is_ok())
                        .then_some(THREAD_PRIORITY(previous)),
                )
            }
        }
    }

    impl Drop for ThreadPriority {
        fn drop(&mut self) {
            if let Some(previous) = self.0 {
                let _ = unsafe { SetThreadPriority(GetCurrentThread(), previous) };
            }
        }
    }

    struct Mmcss {
        handle: HANDLE,
        previous_priority: Option<THREAD_PRIORITY>,
    }

    impl Mmcss {
        fn enter() -> Option<Self> {
            unsafe {
                let previous = GetThreadPriority(GetCurrentThread());
                let previous_priority = (previous != i32::MAX).then_some(THREAD_PRIORITY(previous));
                let mut task = 0;
                let handle = AvSetMmThreadCharacteristicsW(w!("Pro Audio"), &mut task)
                    .or_else(|_| {
                        task = 0;
                        AvSetMmThreadCharacteristicsW(w!("Audio"), &mut task)
                    })
                    .ok()?;
                let registration = Self {
                    handle,
                    previous_priority,
                };
                AvSetMmThreadPriority(handle, AVRT_PRIORITY_CRITICAL).ok()?;
                Some(registration)
            }
        }
    }

    impl Drop for Mmcss {
        fn drop(&mut self) {
            unsafe {
                let _ = AvRevertMmThreadCharacteristics(self.handle);
                // Windows MMCSS can leave an elevated Win32 priority after AvSetMmThreadPriority.
                if let Some(previous) = self.previous_priority {
                    let _ = SetThreadPriority(GetCurrentThread(), previous);
                }
            }
        }
    }

    pub struct AudioRealtimeThreadGuard {
        _mmcss: Option<Mmcss>,
        _fallback: Option<ThreadPriority>,
        _qos: ThreadQos,
    }

    impl AudioRealtimeThreadGuard {
        pub fn enter() -> Self {
            let qos = ThreadQos::disable_throttling();
            let mmcss = Mmcss::enter();
            Self {
                _fallback: mmcss
                    .is_none()
                    .then(|| ThreadPriority::set(THREAD_PRIORITY_TIME_CRITICAL)),
                _mmcss: mmcss,
                _qos: qos,
            }
        }
    }

    pub struct AudioDecodeThreadGuard {
        _priority: ThreadPriority,
        _qos: ThreadQos,
    }

    impl AudioDecodeThreadGuard {
        pub fn enter() -> Self {
            Self {
                _qos: ThreadQos::disable_throttling(),
                _priority: ThreadPriority::set(THREAD_PRIORITY_ABOVE_NORMAL),
            }
        }
    }

    thread_local! {
        static CALLBACK_SCHEDULING: AudioRealtimeThreadGuard = AudioRealtimeThreadGuard::enter();
    }

    #[inline]
    pub fn ensure_current_thread_realtime() {
        let _ = CALLBACK_SCHEDULING.try_with(|_| {});
    }

    #[cfg(test)]
    mod tests {
        include!("audio_realtime_tests.rs");
    }
}

#[cfg(windows)]
pub use windows_scheduling::*;

#[cfg(not(windows))]
mod portable {
    pub fn elevate_audio_host_process() {}
    pub fn ensure_current_thread_realtime() {}

    pub struct PlaybackBoostGuard;
    impl PlaybackBoostGuard {
        pub fn enter() -> Self {
            Self
        }
    }

    pub struct AudioRealtimeThreadGuard;
    impl AudioRealtimeThreadGuard {
        pub fn enter() -> Self {
            Self
        }
    }

    pub struct AudioDecodeThreadGuard;
    impl AudioDecodeThreadGuard {
        pub fn enter() -> Self {
            Self
        }
    }
}

#[cfg(not(windows))]
pub use portable::*;
