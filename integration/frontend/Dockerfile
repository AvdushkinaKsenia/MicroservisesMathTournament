FROM nginx:stable-alpine
RUN apk add --no-cache curl
COPY nginx.conf /etc/nginx/conf.d/default.conf
COPY results.js results.css /usr/share/nginx/html/integration/
