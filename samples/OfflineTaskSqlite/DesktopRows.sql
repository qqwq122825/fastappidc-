SELECT line, account, password, result, elapsed_ms, timeout_count,
       entry_switch_count, attempt_count, device_used, device_limit, reason_code
FROM checkpointed_results
WHERE simulated = 1
/*account*/ AND account = $account
/*category*/ AND result = $category
/*both*/ AND +result = $category
ORDER BY line DESC
LIMIT 100;
