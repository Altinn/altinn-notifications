CREATE OR REPLACE FUNCTION notifications.updateexpirednotifications_v2(
    _source TEXT,
    _limit INT,
    _expiry_offset_seconds INT DEFAULT 300
)
RETURNS SETOF UUID
LANGUAGE plpgsql
AS $$
BEGIN
    -- Validate inputs
        IF _limit <= 0 THEN
            RAISE EXCEPTION 'Limit must be greater than 0';
        END IF;

    -- Use lower() for case-insensitive comparison of the notification type
    IF lower(_source) = 'email' THEN
        -- If the type is 'email', run the update on the emailnotifications table
        RETURN QUERY
        WITH claimed_orders AS MATERIALIZED (
            SELECT n._id
            FROM notifications.emailnotifications n
            JOIN notifications.orders o ON o._id = n._orderid
            WHERE n.result = 'Succeeded'::emailnotificationresulttype
                AND n.expirytime < (now() - make_interval(secs => _expiry_offset_seconds))
            ORDER BY n.expirytime, n._id
            FOR UPDATE OF o SKIP LOCKED
            LIMIT _limit
        ),
        claimed_rows AS (
            SELECT n._id
            FROM notifications.emailnotifications n
            JOIN claimed_orders c ON c._id = n._id
            WHERE n.result = 'Succeeded'::emailnotificationresulttype
                AND n.expirytime < (now() - make_interval(secs => _expiry_offset_seconds))
            FOR UPDATE OF n SKIP LOCKED
        ),
        updated_rows AS (
            UPDATE notifications.emailnotifications
            SET result = 'Failed_TTL'::emailnotificationresulttype,
                resulttime = now()
            WHERE _id IN (SELECT _id FROM claimed_rows)
            RETURNING alternateid -- Return all alternateids from updated rows
        )
        -- Select the unique alternateids from the CTE
        SELECT alternateid
        FROM updated_rows;

    ELSIF lower(_source) = 'sms' THEN
        -- If the type is 'sms', run the update on the smsnotifications table
        RETURN QUERY
        WITH claimed_orders AS MATERIALIZED (
            SELECT n._id
            FROM notifications.smsnotifications n
            JOIN notifications.orders o ON o._id = n._orderid
            WHERE n.result = 'Accepted'::smsnotificationresulttype
                AND n.expirytime < (now() - make_interval(secs => _expiry_offset_seconds))
            ORDER BY n.expirytime, n._id
            FOR UPDATE OF o SKIP LOCKED
            LIMIT _limit
        ),
        claimed_rows AS (
            SELECT n._id
            FROM notifications.smsnotifications n
            JOIN claimed_orders c ON c._id = n._id
            WHERE n.result = 'Accepted'::smsnotificationresulttype
                AND n.expirytime < (now() - make_interval(secs => _expiry_offset_seconds))
            FOR UPDATE OF n SKIP LOCKED
        ),
        updated_rows AS (
            UPDATE notifications.smsnotifications
            SET result = 'Failed_TTL'::smsnotificationresulttype,
                resulttime = now()
            WHERE _id IN (SELECT _id FROM claimed_rows)
            RETURNING alternateid -- Return all alternateids from updated rows
        )
        -- Select the unique alternateids from the CTE
        SELECT alternateid
        FROM updated_rows;
        
    ELSE
        -- Throw an exception if an invalid type was provided
        RAISE EXCEPTION 'Invalid notification type: %. Allowed values are ''email'' or ''sms''.', _source;
    END IF;

END;
$$;

-- Add a comment to the function for documentation purposes
COMMENT ON FUNCTION notifications.updateexpirednotifications_v2(TEXT, INT, INT) IS 
'Locks parent orders before notifications using SKIP LOCKED at both levels, retaining locks until transaction end.
Order locks never wait, so concurrent batches cannot deadlock by acquiring shared orders in opposite order.
Updates the result of expired email or sms notifications to ''Failed_TTL''.
Parameters:
- _source (TEXT): notification type (''email'' or ''sms'')
- _limit (INT): maximum number of records to update
- _expiry_offset_seconds (INT): grace period in seconds before marking as expired (default: 300)
Returns a set of unique alternateid for the updated records.';
