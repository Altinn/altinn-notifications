CREATE OR REPLACE FUNCTION notifications.getorder_pastsendtime_v2()
    RETURNS TABLE(_id bigint, notificationorder jsonb)
    LANGUAGE 'plpgsql'
AS $BODY$
BEGIN
    RETURN QUERY
		SELECT orders._id AS _id, orders.notificationorder AS notificationorder
		FROM notifications.orders AS orders
		WHERE orders.processedstatus = 'Registered'::orderprocessingstate AND orders.requestedsendtime <= now() + INTERVAL '1 minute'
		ORDER BY orders.requestedsendtime ASC, orders._id ASC
		LIMIT 1
		FOR UPDATE SKIP LOCKED;
END;
$BODY$;