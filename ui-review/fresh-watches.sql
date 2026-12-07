-- Run by review.sh setup on the seeded clone (recall_uireview) right after it
-- is copied from recall_db, before seed.sql; never against recall_db.
--
-- The clone's history is the dev user's real one, and it only ages: once the
-- latest watch is more than Library:DormantAfterDays (90) days old, every
-- series in progress counts as "haven't watched in a while", Continue watching
-- is empty, and the Dashboard shots that press a card cannot run. So every one
-- of the dev user's episode watches is moved forward by the same whole number
-- of days, which puts the latest on yesterday (UTC) and keeps the gaps between
-- watches, their order and their time of day. A history already that recent is
-- left alone (the offset is never negative).
--
-- Only watched_utc moves: it is what the Dashboard's and the digest's rules
-- read (the continue-watching order and the dormant group). created_utc and
-- updated_utc are bookkeeping no rule reads. The dev user's tracked series all
-- have watches, so their added date decides nothing; the series seed.sql adds,
-- and the watches it moves months back for the dormant group, are dated from
-- now() by the seed itself, after this.
--
-- Prints the offset in days, which review.sh logs.

WITH offset_days AS (
    SELECT greatest(0, ((now() AT TIME ZONE 'UTC')::date - 1)
                       - (max(watched_utc) AT TIME ZONE 'UTC')::date) AS days
    FROM episode_watch
    WHERE user_id = '11111111-1111-1111-1111-111111111111'
), moved AS (
    UPDATE episode_watch w
    SET watched_utc = w.watched_utc + o.days * interval '1 day'
    FROM offset_days o
    WHERE w.user_id = '11111111-1111-1111-1111-111111111111' AND o.days > 0
    RETURNING 1
)
SELECT days FROM offset_days;
