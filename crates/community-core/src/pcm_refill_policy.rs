//! Decoded PCM credits from completed local decoder reads.
pub(super) struct RefillPolicy {
    sequence: u64,
    running_ms: u64,
}

impl Default for RefillPolicy {
    fn default() -> Self {
        Self {
            sequence: 0,
            running_ms: 1200,
        }
    }
}

impl RefillPolicy {
    pub(super) fn observe(&mut self, sample: Option<(u64, u64)>) -> bool {
        let Some((sequence, elapsed_ms)) = sample else {
            return false;
        };
        if sequence == 0 || sequence <= self.sequence {
            return false;
        }
        self.sequence = sequence;
        let target = elapsed_ms.saturating_add(400).clamp(1200, 4000);
        let next = if target >= self.running_ms {
            target
        } else {
            self.running_ms.saturating_sub(125).max(target)
        };
        let changed = self.running_ms != next;
        self.running_ms = next;
        changed
    }

    pub(super) fn running_ms(&self) -> u64 {
        self.running_ms
    }
    pub(super) fn prepared_ms(&self) -> u64 {
        if self.running_ms == 1200 {
            500
        } else {
            self.running_ms.clamp(600, 2500)
        }
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn fast_slow_fast_is_bounded_and_duplicate_ticks_do_not_decay() {
        let mut policy = RefillPolicy::default();
        assert!(!policy.observe(None));
        assert!(!policy.observe(Some((1, 60))));
        assert_eq!((policy.prepared_ms(), policy.running_ms()), (500, 1200));
        assert!(policy.observe(Some((2, 1640))));
        assert_eq!((policy.prepared_ms(), policy.running_ms()), (2040, 2040));
        assert!(!policy.observe(Some((2, 40))));
        assert_eq!(policy.running_ms(), 2040);
        assert!(policy.observe(Some((3, 40))));
        assert_eq!(policy.running_ms(), 1915);
        for sequence in 4..20 {
            policy.observe(Some((sequence, 40)));
        }
        assert_eq!((policy.prepared_ms(), policy.running_ms()), (500, 1200));
        policy.observe(Some((20, u64::MAX)));
        assert_eq!((policy.prepared_ms(), policy.running_ms()), (2500, 4000));
        assert!(!policy.observe(Some((19, 10))));
        assert_eq!(policy.running_ms(), 4000);
    }
}
