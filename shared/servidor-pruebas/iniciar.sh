#!/bin/sh
# Servidor IMAP y SMTP de pruebas, solo en este equipo. Ctrl+C lo detiene. Usuario demouser, contraseña demopass.
# Todo lo que genera va a ./datos (excluido del repositorio).
set -e
cd "$(dirname "$0")"
mkdir -p datos && cd datos
[ -d venv ] || { python3 -m venv venv; ./venv/bin/pip install --quiet pymap==0.25.2 aiosmtpd==1.4.6; }
[ -f cert.pem ] || openssl req -x509 -newkey rsa:2048 -nodes -keyout key.pem -out cert.pem -days 365 -subj /CN=localhost -addext subjectAltName=DNS:localhost 2>/dev/null
./venv/bin/pymap --host 127.0.0.1 --port 11143 --cert cert.pem --key key.pem dict --demo-data > imap.log 2>&1 & IMAP=$!
./venv/bin/python ../smtpd.py "$PWD/enviados" > smtp.log 2>&1 & SMTP=$!
trap 'kill $IMAP $SMTP 2>/dev/null' EXIT INT TERM
echo "IMAP en localhost:11143 y SMTP en localhost:11587"
echo "Para las pruebas: export MAILTO_TEST_SERVER=\"$PWD/enviados\""
wait
