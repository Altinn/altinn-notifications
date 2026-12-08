CREATE OR REPLACE PROCEDURE notifications.insertsmsnotification_v3(
    _orderid bigint,
    _alternateid uuid,
    _recipientorgno TEXT,
    _recipientnin TEXT,
    _mobilenumber TEXT,
    _customizedbody TEXT,
    _result TEXT,
    _resulttime timestamptz,
    _expirytime timestamptz,
    _sendingtimepolicy smallint
)
LANGUAGE 'plpgsql'
AS $BODY$
BEGIN
    INSERT INTO notifications.smsnotifications(
        _orderid,
        alternateid,
        recipientorgno,
        recipientnin,
        mobilenumber,
        customizedbody,
        result,
        resulttime,
        expirytime,
        sendingtimepolicy
    )
    VALUES (
        _orderid,
        _alternateid,
        _recipientorgno,
        _recipientnin,
        _mobilenumber,
        _customizedbody,
        _result::smsnotificationresulttype,
        _resulttime,
        _expirytime,
        _sendingtimepolicy
    );
END;
$BODY$;

ALTER PROCEDURE notifications.insertsmsnotification_v3(bigint, uuid, text, text, text, text, text, text, timestamptz, timestamptz, smallint)
    OWNER TO platform_notifications_admin;

COMMENT ON PROCEDURE notifications.insertsmsnotification_v3(bigint, uuid, text, text, text, text, text, text, timestamptz, timestamptz, smallint)
    IS 'Inserts a new SMS notification linked to the given order.'