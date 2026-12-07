FROM php:8.3-apache
RUN apt-get update && apt-get install -y --no-install-recommends libzip-dev \
    && docker-php-ext-install pdo_mysql zip \
    && rm -rf /var/lib/apt/lists/*
RUN printf 'upload_max_filesize=32M\npost_max_size=36M\n' > /usr/local/etc/php/conf.d/forever-sync.ini
