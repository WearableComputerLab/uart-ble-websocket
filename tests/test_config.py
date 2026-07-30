from __future__ import annotations

import pytest

from uart_ble_websocket.config import (
    NUS_RX_CHAR_UUID,
    NUS_SERVICE_UUID,
    AppConfig,
    BleConfig,
    ConfigError,
    WsConfig,
    apply_overrides,
    load,
)


def write_config(tmp_path, text: str):
    path = tmp_path / "config.toml"
    path.write_text(text, encoding="utf-8")
    return path


def test_defaults_are_loopback_and_nus():
    cfg = load()
    assert cfg.ws.host == "127.0.0.1"
    assert cfg.ws.port == 8765
    assert cfg.ws.is_loopback
    assert cfg.ble.service_uuid == NUS_SERVICE_UUID
    assert cfg.ble.rx_char_uuid == NUS_RX_CHAR_UUID
    # Nothing to connect to, so the bridge waits for a client command.
    assert cfg.ble.auto_connect is False


def test_auto_connect_defaults_on_when_a_target_is_given(tmp_path):
    cfg = load(write_config(tmp_path, 'ble.name = "MyDevice"\n'))
    assert cfg.ble.auto_connect is True
    assert cfg.ble.name == "MyDevice"


def test_auto_connect_can_be_forced_off(tmp_path):
    cfg = load(write_config(tmp_path, 'ble.name = "X"\nble.auto_connect = false\n'))
    assert cfg.ble.auto_connect is False


def test_auto_connect_without_target_is_rejected(tmp_path):
    with pytest.raises(ConfigError, match="no device target"):
        load(write_config(tmp_path, "ble.auto_connect = true\n"))


def test_short_uuids_are_normalised(tmp_path):
    cfg = load(write_config(tmp_path, '[ble]\nservice_uuid = "180d"\n'))
    assert cfg.ble.service_uuid == "0000180d-0000-1000-8000-00805f9b34fb"


def test_invalid_uuid_is_rejected(tmp_path):
    with pytest.raises(ConfigError, match="not a valid UUID"):
        load(write_config(tmp_path, '[ble]\nservice_uuid = "nope"\n'))


def test_unknown_key_is_reported(tmp_path):
    with pytest.raises(ConfigError, match="unknown key"):
        load(write_config(tmp_path, "[ble]\nadress = \"AA\"\n"))


def test_wrong_type_is_reported(tmp_path):
    with pytest.raises(ConfigError, match="ws.port must be int"):
        load(write_config(tmp_path, '[ws]\nport = "8765"\n'))


def test_bool_is_not_accepted_as_int(tmp_path):
    with pytest.raises(ConfigError, match="must be an integer"):
        load(write_config(tmp_path, "[ws]\nport = true\n"))


def test_missing_file(tmp_path):
    with pytest.raises(ConfigError, match="not found"):
        load(tmp_path / "absent.toml")


def test_malformed_toml(tmp_path):
    with pytest.raises(ConfigError, match="not valid TOML"):
        load(write_config(tmp_path, "[ws\n"))


def test_non_loopback_without_token_is_refused(tmp_path):
    with pytest.raises(ConfigError, match="without authentication"):
        load(write_config(tmp_path, '[ws]\nhost = "0.0.0.0"\n'))


def test_non_loopback_with_token_is_allowed(tmp_path):
    cfg = load(write_config(tmp_path, '[ws]\nhost = "0.0.0.0"\ntoken = "s3cret"\n'))
    assert cfg.ws.token == "s3cret"
    assert not cfg.ws.is_loopback


def test_non_loopback_with_explicit_opt_out_is_allowed(tmp_path):
    cfg = load(write_config(tmp_path, '[ws]\nhost = "0.0.0.0"\nallow_insecure = true\n'))
    assert cfg.ws.allow_insecure is True


def test_localhost_hostname_counts_as_loopback(tmp_path):
    assert load(write_config(tmp_path, '[ws]\nhost = "localhost"\n')).ws.is_loopback


def test_identical_rx_and_tx_uuids_rejected(tmp_path):
    text = f'[ble]\nrx_char_uuid = "{NUS_SERVICE_UUID}"\ntx_char_uuid = "{NUS_SERVICE_UUID}"\n'
    with pytest.raises(ConfigError, match="must differ"):
        load(write_config(tmp_path, text))


def test_backoff_bounds_are_checked(tmp_path):
    text = "[ble]\nreconnect_initial_delay = 10.0\nreconnect_max_delay = 1.0\n"
    with pytest.raises(ConfigError, match="reconnect_max_delay"):
        load(write_config(tmp_path, text))


def test_zero_ping_interval_disables_keepalive(tmp_path):
    cfg = load(write_config(tmp_path, "[ws]\nping_interval = 0\nping_timeout = 0\n"))
    assert cfg.ws.ping_interval is None
    assert cfg.ws.ping_timeout is None


def test_negative_ping_interval_rejected(tmp_path):
    with pytest.raises(ConfigError, match="ping_interval must be 0"):
        load(write_config(tmp_path, "[ws]\nping_interval = -1\n"))


def test_bad_log_level(tmp_path):
    with pytest.raises(ConfigError, match="log_level"):
        load(write_config(tmp_path, 'log_level = "CHATTY"\n'))


def test_overrides_ignore_none_and_apply_values():
    base = AppConfig(ble=BleConfig(), ws=WsConfig())
    cfg = apply_overrides(base, ws_port=9000, ws_host=None, log_level="DEBUG")
    assert cfg.ws.port == 9000
    assert cfg.ws.host == "127.0.0.1"
    assert cfg.log_level == "DEBUG"


def test_target_override_turns_on_auto_connect():
    base = AppConfig(ble=BleConfig(), ws=WsConfig())
    assert base.ble.auto_connect is False
    cfg = apply_overrides(base, ble_address="AA:BB:CC:DD:EE:FF")
    assert cfg.ble.auto_connect is True


def test_overrides_are_revalidated():
    base = AppConfig(ble=BleConfig(), ws=WsConfig())
    with pytest.raises(ConfigError, match="without authentication"):
        apply_overrides(base, ws_host="0.0.0.0")
