-- FASE 1.5: OTP at-rest hashing and per-challenge attempt tracking.
-- Apply before deploying the corresponding API build.

ALTER TABLE otp_codes
    MODIFY code VARCHAR(80) NOT NULL,
    ADD COLUMN failed_attempts TINYINT UNSIGNED NOT NULL DEFAULT 0 AFTER is_used;

-- Existing challenges contain plaintext values and must not survive deployment.
UPDATE otp_codes
SET is_used = 1
WHERE is_used = 0;
