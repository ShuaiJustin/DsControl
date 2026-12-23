# Live-device read-only probe safety

`DsControl.ReadOnlyProbe` is the only Phase 1 tool approved for direct checks against a real access-control device. It observes the TLS certificate, pins that exact leaf certificate for the remainder of the run, and performs authenticated reads only.

## Allowed traffic

The probe may perform a TLS handshake and authenticated `GET` requests to these paths only:

- `/ISAPI/System/deviceInfo`
- `/ISAPI/AccessControl/capabilities`
- `/ISAPI/AccessControl/RemoteControl/door/capabilities`
- `/ISAPI/AccessControl/AcsWorkStatus`
- `/ISAPI/AccessControl/DoorStatusWeekPlanCfg/capabilities?format=json`
- `/ISAPI/AccessControl/DoorStatusWeekPlanCfg/1?format=json`
- `/ISAPI/AccessControl/DoorStatusHolidayPlanCfg/1?format=json`
- `/ISAPI/AccessControl/DoorStatusHolidayGroupCfg/1?format=json`
- `/ISAPI/AccessControl/DoorStatusPlanTemplate/1?format=json`
- `/ISAPI/AccessControl/DoorStatusPlan/1?format=json`

The probe must never call a `PUT`, `POST`, `PATCH`, or `DELETE` endpoint. In particular, it must never call `/ISAPI/AccessControl/RemoteControl/door/{doorNumber}` or write to any schedule/configuration endpoint.

Automated tests run against the local fake HTTPS device and assert that a successful probe makes ten authenticated reads and zero command/write attempts. The six schedule reads validate the supported plan range, segment limit, status values, current plan resources, template 1, and door 1 assignment state.

## Credential handling

- Supply the URL, username, and password only through the current process environment.
- Command-line arguments are rejected so the password cannot appear in process listings or shell history.
- The probe never prints credentials, authorization headers, raw device errors, or stack traces.
- Clear the three variables immediately after the run.
- Do not save real credentials in scripts, source files, `.env` files, test data, screenshots, logs, or issue descriptions.

Example for an interactive PowerShell session:

```powershell
$env:DSCONTROL_DEVICE_URL = 'https://device-address'
$env:DSCONTROL_DEVICE_USER = 'device-user'
$securePassword = Read-Host 'Device password' -AsSecureString
$passwordPointer = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($securePassword)
try {
    $env:DSCONTROL_DEVICE_PASSWORD = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($passwordPointer)
    dotnet run --project tools/DsControl.ReadOnlyProbe --no-launch-profile
}
finally {
    [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($passwordPointer)
    Remove-Item Env:DSCONTROL_DEVICE_URL -ErrorAction SilentlyContinue
    Remove-Item Env:DSCONTROL_DEVICE_USER -ErrorAction SilentlyContinue
    Remove-Item Env:DSCONTROL_DEVICE_PASSWORD -ErrorAction SilentlyContinue
    $securePassword.Dispose()
}
```

Review the displayed TLS protocol and SHA-256 certificate fingerprint before treating the device identity output as trusted. A certificate change on a later run requires a new operator review.

## Failure rules

Stop without retrying write operations because there are no write operations in this tool. If the probe reports a TLS, authentication, timeout, transport, or invalid-response failure, investigate the network/device configuration separately. Do not substitute a manual `curl -X PUT`, browser action, SSH command, or vendor configuration change during Phase 1 verification.
