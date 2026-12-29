CREATE OR REPLACE FUNCTION notifications.updateemailnotification_v5(
    _result text,
    _operationid text,
    _alternateid uuid,
    _deliveryreport jsonb,
    _total_attachment_size_bytes BIGINT
)
RETURNS TABLE (
    alternateid uuid,
    was_updated boolean,
    is_expired boolean
)
LANGUAGE plpgsql
AS $$
DECLARE
    v_now TIMESTAMPTZ := now();
BEGIN
    -- Sentinel row returned for both "no identifier provided" and "notification not found" cases.
    IF _alternateid IS NULL AND _operationid IS NULL THEN
        RETURN QUERY SELECT NULL::uuid, false, false;
        RETURN;
    END IF;

    PERFORM 1
    FROM notifications.orders o
    JOIN notifications.emailnotifications e ON e._orderid = o._id
    WHERE (_alternateid IS NOT NULL AND e.alternateid = _alternateid)
        OR (_alternateid IS NULL AND _operationid IS NOT NULL AND e.operationid = _operationid)
    FOR UPDATE OF o;

    -- Lock before evaluating status precedence so concurrent updates use the latest committed row.
    RETURN QUERY
    WITH target AS (
        SELECT e._id,
            e.expirytime > v_now AND NOT (
                _deliveryreport IS NULL AND (
                    e.deliveryreport IS NOT NULL OR (
                        _result IN ('New', 'Sending', 'Retrying', 'Succeeded')
                        AND e.result NOT IN ('New', 'Sending', 'Retrying', 'Succeeded')
                    )
                )
            ) AS update_status,
            e.expirytime <= v_now AS expired
        FROM notifications.emailnotifications e
        WHERE
            (_alternateid IS NOT NULL AND e.alternateid = _alternateid) OR
            (_alternateid IS NULL AND _operationid IS NOT NULL AND e.operationid = _operationid)
        FOR UPDATE
    )
    UPDATE notifications.emailnotifications e
    SET
        result = CASE
            WHEN target.update_status THEN _result::emailnotificationresulttype
            ELSE e.result
        END,
        resulttime = CASE
            WHEN target.update_status THEN v_now
            ELSE e.resulttime
        END,
        operationid = CASE
            WHEN NOT target.expired AND _alternateid IS NOT NULL
            THEN COALESCE(_operationid, e.operationid)
            ELSE e.operationid
        END,
        deliveryreport = CASE
            WHEN NOT target.expired THEN COALESCE(_deliveryreport, e.deliveryreport)
            ELSE e.deliveryreport
        END,
        total_attachment_size_bytes = CASE
            WHEN NOT target.expired THEN COALESCE(_total_attachment_size_bytes, e.total_attachment_size_bytes)
            ELSE e.total_attachment_size_bytes
        END
    FROM target
    WHERE e._id = target._id
    RETURNING e.alternateid, target.update_status, target.expired;

    IF NOT FOUND THEN
        RETURN QUERY SELECT NULL::uuid, false, false;
    END IF;
END;
$$;

ALTER FUNCTION notifications.updateemailnotification_v4(
    _result text,
    _operationid text,
    _alternateid uuid,
    _deliveryreport jsonb,
    _total_attachment_size_bytes BIGINT
)
    OWNER TO platform_notifications_admin;

COMMENT ON FUNCTION notifications.updateemailnotification_v4 IS
'Updates an email notification result, resulttime, operationid, deliveryreport,
and total_attachment_size_bytes by alternateid or operationid, with expiry validation.
A delivery report takes precedence over a later status update without a report.
An intermediate status cannot replace an existing final result.
Non-null delivery reports and attachment sizes are stored only before expiry; null preserves the existing value.

Return values:
- alternateid: UUID of the notification (NULL if not found)
- was_updated: true if the status update was accepted
- is_expired: true if expirytime <= now()

Precedence: alternateid takes priority over operationid when both are non-null.';
