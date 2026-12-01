#!/usr/bin/env bash

set -o pipefail

sudo docker compose down --rmi local
sudo docker compose build --no-cache
sudo docker compose up
