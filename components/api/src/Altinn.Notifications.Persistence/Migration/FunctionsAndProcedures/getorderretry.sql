CREATE OR REPLACE FUNCTION notifications.getorder_retry_v2(_retry_delay interval)
    RETURNS TABLE(_id bigint, notificationorder jsonb)
    LANGUAGE 'plpgsql'
AS $BODY$
BEGIN
    RETURN QUERY
		SELECT orders._id AS _id, orders.notificationorder AS notificationorder
		FROM notifications.orders AS orders
		WHERE orders.processedstatus = 'Retrying'::orderprocessingstate AND orders.processed <= now() - _retry_delay
		ORDER BY orders.processed ASC, orders._id ASC
		LIMIT 1
		FOR UPDATE SKIP LOCKED;
END;
$BODY$;