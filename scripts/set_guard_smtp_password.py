#!/usr/bin/env python3
"""Ask for an SMTP app password in a macOS hidden dialog and store it in ignored .env."""
from pathlib import Path
import subprocess
import sys

root = Path(__file__).resolve().parents[1]
env = root / ".env"
if not env.exists():
    sys.exit("Create .env with AUTH_SIGNING_KEY first.")

dialog = 'text returned of (display dialog "Nhập App Password cho Gmail gửi cảnh báo HomeSentinel (không nhập trong chat):" default answer "" with hidden answer buttons {"Hủy", "Lưu"} default button "Lưu")'
try:
    result = subprocess.run(["/usr/bin/osascript", "-e", dialog], capture_output=True, text=True, timeout=300, check=True)
except (subprocess.CalledProcessError, subprocess.TimeoutExpired):
    sys.exit("Đã hủy hoặc quá thời gian; chưa lưu mật khẩu.")

password = "".join(result.stdout.split())
if len(password) != 16 or any(ch in password for ch in "\r\n="):
    sys.exit("App Password cần đúng 16 ký tự sau khi bỏ khoảng trắng; chưa lưu.")

lines = env.read_text().splitlines()
lines = [line for line in lines if not line.startswith("GUARD_SMTP_PASSWORD=")]
lines.append("GUARD_SMTP_PASSWORD=" + password)
env.write_text("\n".join(lines) + "\n")
env.chmod(0o600)
print("Đã lưu mật khẩu ứng dụng vào .env (không hiển thị giá trị).")
