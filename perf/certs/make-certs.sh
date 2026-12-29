#!/bin/sh
# Creates the test CA and the server certificate used by the TLS rows, for localhost and for the address or name in the
# first argument, if any. Never use these outside the benchmark.
set -e
cd "$(dirname "$0")"
names='DNS:localhost, IP:127.0.0.1'
case $1 in
    '') ;;
    *[!0-9.]*) names="$names, DNS:$1" ;;
    *) names="$names, IP:$1" ;;
esac
[ -f server.p12 ] && { [ -z "$1" ] || [ "$(cat names)" = "$names" ]; } && exit 0
# Every extension is spelled out, because the defaults differ between OpenSSL and the LibreSSL of macOS. Ice needs the
# basic constraints of the CA and the subject key identifier of the server certificate on macOS.
cat > config <<END
[req]
distinguished_name = name
[name]
[ca]
basicConstraints = critical, CA:TRUE
keyUsage = critical, keyCertSign, cRLSign
subjectKeyIdentifier = hash
[server]
basicConstraints = critical, CA:FALSE
subjectAltName = $names
extendedKeyUsage = serverAuth
subjectKeyIdentifier = hash
authorityKeyIdentifier = keyid
END
openssl req -x509 -newkey rsa:2048 -nodes -days 3650 -subj "/CN=Ice benchmark CA" -config config -extensions ca \
    -keyout ca.key -out ca.pem 2>/dev/null
openssl req -newkey rsa:2048 -nodes -subj "/CN=localhost" -config config -keyout server.key -out server.csr 2>/dev/null
openssl x509 -req -in server.csr -CA ca.pem -CAkey ca.key -CAcreateserial -days 3650 -extfile config \
    -extensions server -out server.pem 2>/dev/null
openssl pkcs12 -export -in server.pem -inkey server.key -certfile ca.pem -name server -passout pass:password -out server.p12
rm -f config server.csr
echo "$names" > names
