# Harness for .github/scripts/questpdf-cpu-check.sh; same SDK/runtime refs as src/backend/Dockerfile.
FROM mcr.microsoft.com/dotnet/sdk:10.0.405-noble@sha256:aff8e56307cc2389d1b07d60a2d9512402361d445be6e24630e1edf89ae50bcd AS build
ARG QUESTPDF_VERSION
WORKDIR /src
COPY QuestPdfCpuCheck.csproj Program.cs ./
RUN test -n "${QUESTPDF_VERSION}" \
    && dotnet publish QuestPdfCpuCheck.csproj -c Release -r linux-x64 --self-contained false -o /app -p:QuestPdfVersion=${QUESTPDF_VERSION}

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-noble@sha256:e4f02c02f087efd118ac2d279306df7ef2c686945dd9e42e53a5666564830cd7 AS native
WORKDIR /app
COPY --from=build /app .
ENTRYPOINT ["dotnet", "/app/QuestPdfCpuCheck.dll"]

# Older QEMU crashes when .NET reads /proc/self/maps; this static build also runs on 24.04.
FROM ubuntu:26.04@sha256:f144425ff09be612d6d9ad965196e9cdc23dae1f42110a8a11a3e9a8198759f7 AS qemu
RUN apt-get update \
    && apt-get install -y --no-install-recommends qemu-user \
    && rm -rf /var/lib/apt/lists/*

FROM mcr.microsoft.com/dotnet/aspnet:10.0.16-noble@sha256:e4f02c02f087efd118ac2d279306df7ef2c686945dd9e42e53a5666564830cd7 AS emulate
RUN apt-get update \
    && apt-get install -y --no-install-recommends gcc libc6-dev \
    && rm -rf /var/lib/apt/lists/*
COPY --from=qemu /usr/bin/qemu-x86_64 /usr/local/bin/qemu-x86_64
COPY avx2-probe.c /probe/avx2-probe.c
RUN gcc -O0 -mavx2 -mfma -mbmi2 -o /probe/avx2-probe /probe/avx2-probe.c
# .NET maps JIT memory twice by default, which QEMU user-mode does not handle
ENV DOTNET_EnableWriteXorExecute=0
WORKDIR /app
COPY --from=build /app .
