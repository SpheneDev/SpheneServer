@echo off
cd ..\..\..\..\
set DOCKER_BUILDKIT=1
docker build -t sphene-server:latest . --target server -f server\Docker\build\Dockerfile
cd server\Docker\build\windows-local