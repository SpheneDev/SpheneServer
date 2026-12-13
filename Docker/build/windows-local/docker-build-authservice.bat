@echo off
cd ..\..\..\..\
set DOCKER_BUILDKIT=1
docker build -t sphene-authservice:latest . --target authservice -f server\Docker\build\Dockerfile
cd server\Docker\build\windows-local
