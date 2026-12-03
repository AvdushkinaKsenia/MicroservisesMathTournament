FROM nginx:stable-alpine
RUN apk add --no-cache curl
COPY nginx.conf /etc/nginx/conf.d/default.conf
COPY results.js /usr/share/nginx/html/integration/results.js
