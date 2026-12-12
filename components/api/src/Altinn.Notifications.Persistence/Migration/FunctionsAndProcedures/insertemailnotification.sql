CREATE OR REPLACE PROCEDURE notifications.insertemailnotification_v3(
    _orderid bigint,
    _alternateid uuid,
    _recipientorgno TEXT,
    _recipientnin TEXT,
    _toaddress TEXT,
    _customizedbody TEXT,
    _customizedsubject TEXT,
    _result TEXT,
    _resulttime timestamptz,
    _expirytime timestamptz,
    _iscomposed BOOLEAN,
    _sendingtimepolicy SMALLINT
)
LANGUAGE 'plpgsql'
AS $BODY$
BEGIN
    INSERT INTO notifications.emailnotifications(
        _orderid,
        alternateid,
        recipientorgno,
        recipientnin,
        toaddress,
        customizedbody,
        customizedsubject,
        result,
        resulttime,
        expirytime,
        iscomposed,
        sendingtimepolicy
    )
    VALUES (
        _orderid,
        _alternateid,
        _recipientorgno,
        _recipientnin,
        _toaddress,
        _customizedbody,
        _customizedsubject,
        _result::emailnotificationresulttype,
        _resulttime,
        _expirytime,
        _iscomposed,
        _sendingtimepolicy
    );
END;
$BODY$;

ALTER PROCEDURE notifications.insertemailnotification_v3(bigint, uuid, text, text, text, text, text, text, timestamptz, timestamptz, boolean, smallint)
    OWNER TO platform_notifications_admin;

COMMENT ON PROCEDURE notifications.insertemailnotification_v3(bigint, uuid, text, text, text, text, text, text, timestamptz, timestamptz, boolean, smallint)
    IS 'Inserts a new email notification linked to the given order.';
