/*

This script was deployed manually to all environments December 17th 2026, by someone with pg_cron rights. It is included here for reference only.

SELECT cron.schedule_in_database(
    'rebuild-index-notifications_emailnotifications_operationid',
    '0 3 * * *',
	$$reindex index concurrently notifications.notifications_emailnotifications_operationid$$,
    'notificationsdb'
);
SELECT cron.schedule_in_database(
    'rebuild-index-notifications_registered_reqtime_idx',
    '10 3 * * *',
	$$reindex index concurrently notifications.notifications_registered_reqtime_idx$$,
    'notificationsdb'
);
SELECT cron.schedule_in_database(
    'rebuild-index-notifications_emailnotifications_expirytime_notcomposed_anytime',
    '20 3 * * *',
	$$reindex index concurrently notifications.notifications_emailnotifications_expirytime_notcomposed_anytime$$,
    'notificationsdb'
);
SELECT cron.schedule_in_database(
    'rebuild-index-notifications_smsnotifications_gatewayreference',
    '30 3 * * *',
	$$reindex index concurrently notifications.notifications_smsnotifications_gatewayreference$$,
    'notificationsdb'
);
SELECT cron.schedule_in_database(
    'rebuild-index-notifications_smsnotifications_expirytime_filtered_daytime',
    '50 3 * * *',
	$$reindex index concurrently notifications.notifications_smsnotifications_expirytime_filtered_daytime$$,
    'notificationsdb'
);
SELECT cron.schedule_in_database(
    'rebuild-index-notifications_emailnotifications_expirytime_notcomposed_daytime',
    '0 4 * * *',
	$$reindex index concurrently notifications.notifications_emailnotifications_expirytime_notcomposed_daytime$$,
    'notificationsdb'
);
SELECT cron.schedule_in_database(
    'rebuild-index-notifications_emailnotifications_expirytime_filtered_composed',
    '10 4 * * *',
	$$reindex index concurrently notifications.notifications_emailnotifications_expirytime_filtered_composed$$,
    'notificationsdb'
);
SELECT cron.schedule_in_database(
    'rebuild-index-notifications_smsnotifications_expirytime_filtered_anytime',
    '20 4 * * *',
	$$reindex index concurrently notifications.notifications_smsnotifications_expirytime_filtered_anytime$$,
    'notificationsdb'
);

*/


