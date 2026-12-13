#!/bin/sh
cd ../../../../
DOCKER_BUILDKIT=1 docker build -t sphene-services:latest . --target services -f server/Docker/build/Dockerfile
cd server/Docker/build/linux-local