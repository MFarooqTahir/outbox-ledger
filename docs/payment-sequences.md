# Payment sequences

## Charge or full reversal

~~~mermaid
sequenceDiagram
    participant Client
    participant API
    participant DB as PostgreSQL
    participant W as Worker
    participant MQ as RabbitMQ
    participant G as Simulator
    Client->>API: POST payment or reversal
    API->>DB: Commit request and outbox
    API-->>Client: 202 and stable reference
    W->>DB: Read pending event
    W->>MQ: Mandatory persistent publish
    MQ-->>W: Routed and confirmed
    W->>DB: Record SentAt
    MQ-->>W: Manual-ack delivery
    W->>G: Payment ID and operation
    G->>DB: Commit result independently
    W->>DB: Lock payment, commit inbox, state and pair
    W->>MQ: Acknowledge
~~~

## Recovery after gateway commit

~~~mermaid
sequenceDiagram
    participant MQ as RabbitMQ
    participant W as Worker
    participant G as Simulator
    participant DB as PostgreSQL
    MQ->>W: Deliver event
    W->>G: Charge
    G->>DB: Commit one success
    Note over W: Process terminated before posting
    MQ->>W: Redeliver to restarted worker
    W->>G: Same payment and operation
    G-->>W: Original success
    W->>DB: Commit Posted, inbox and two entries
    W->>MQ: Acknowledge
~~~

A crash after local commit is different. The inbox already exists, so redelivery skips the simulator and acknowledges. A distinct event ID still encounters the operation identity under the payment lock.
