#!/usr/bin/env bash

set -o pipefail

sudo chown -R 1654:1654 data/

sudo docker compose down --rmi local
sudo docker compose build --no-cache
sudo docker compose up
