FROM python:3.13-alpine

WORKDIR /broker
COPY broker.py /broker/broker.py
RUN chmod 0555 /broker/broker.py
EXPOSE 8765
ENTRYPOINT ["python3", "/broker/broker.py"]
