# ---------- 编译阶段：SDK 6.0 发布后端产物 ----------
FROM mcr.microsoft.com/dotnet/sdk:6.0 AS build
WORKDIR /src
COPY . .
RUN dotnet publish dy.net.csproj -c Release -o /app/publish

# ---------- 运行阶段：复用官方镜像（前端 dist / ffmpeg 已在内），覆盖后端产物并加装 exiftool ----------
FROM ccr.ccs.tencentyun.com/jianzhichu/dysync:latest AS runtime
WORKDIR /app

# 覆盖编译后的后端 dll / 配置；官方镜像内 /app/app/dist 前端产物保留不动
COPY --from=build /app/publish/ /app/

# exiftool：图片 EXIF 拍摄时间回写（缺失时降级只写 mtime）
RUN apt-get -o Acquire::Retries=5 update && \
    apt-get -o Acquire::Retries=5 install -y --no-install-recommends libimage-exiftool-perl && \
    rm -rf /var/lib/apt/lists/*

ENV ASPNETCORE_URLS=http://*:10101
ENV TZ=Asia/Shanghai
ENTRYPOINT ["dotnet", "dy.net.dll"]
