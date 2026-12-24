"""Use a synthetic app and never read local credentials or network settings."""
from types import SimpleNamespace

import pytest
import qrcode

from app import api, config


@pytest.mark.parametrize("bound, expected", [(None, 18770), (18942, 18942)])
def test_qr_and_server_info_use_the_listening_port(monkeypatch, bound, expected):
    monkeypatch.setenv("AVM_PORT", "18770")
    monkeypatch.setattr(api, "_lan_addresses", lambda: ["192.0.2.20"])
    monkeypatch.setattr(api, "_bind_host", lambda request: "0.0.0.0")
    monkeypatch.setattr(config, "ensure_access_token", lambda: "test-only")
    request = SimpleNamespace(app=SimpleNamespace(state=SimpleNamespace(bind_port=bound)))
    info = api.server_info(request)
    assert info["port"] == expected
    assert info["access_urls"][-1] == f"http://192.0.2.20:{expected}/"
    encoded = []
    add_data = qrcode.QRCode.add_data

    def capture(qr, text, *args, **kwargs):
        encoded.append(text)
        return add_data(qr, text, *args, **kwargs)

    monkeypatch.setattr(qrcode.QRCode, "add_data", capture)
    api.server_qr(request)
    api.server_qr(request, "player.local")
    api.server_qr(request, "https://player.example:443/")
    assert encoded == [info["access_urls"][-1], f"http://player.local:{expected}/", "https://player.example:443/"]
